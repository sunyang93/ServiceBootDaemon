using Microsoft.Extensions.Options;
using ServiceBootDaemon.Models;
using ServiceBootDaemon.Options;
using ServiceBootDaemon.Services;

namespace ServiceBootDaemon
{
    public class PackageCheckWorker(
        ILogger<PackageCheckWorker> logger,
        S3ObjectLocator objectLocator,
        S3ObjectDownloader objectDownloader,
        ArchiveExtractor archiveExtractor,
        ServiceInstaller serviceInstaller,
        IOptions<S3Options> options) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var settings = options.Value;
            var queryInterval = TimeSpan.FromSeconds(settings.PollIntervalSeconds);
            var queryTimeout = TimeSpan.FromSeconds(settings.QueryTimeoutSeconds);
            var downloadTimeout = TimeSpan.FromSeconds(settings.DownloadTimeoutSeconds);

            using var timer = new PeriodicTimer(queryInterval);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await QueryAndDownloadLatestAsync(queryTimeout, downloadTimeout, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "查询或下载 S3 对象失败，等待下个查询周期（{Seconds} 秒后）",
                        queryInterval.TotalSeconds);
                }

                try
                {
                    if (!await timer.WaitForNextTickAsync(stoppingToken))
                    {
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task QueryAndDownloadLatestAsync(
            TimeSpan queryTimeout,
            TimeSpan downloadTimeout,
            CancellationToken stoppingToken)
        {
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            queryCts.CancelAfter(queryTimeout);

            ArtifactObject? latest;
            try
            {
                latest = await objectLocator.FindLatestAsync(queryCts.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // 查询超时：放弃本次查询，不进行重试，等待下一个查询周期。
                logger.LogWarning(
                    "查询 S3 对象超时（{Timeout} 秒），放弃本次查询，不自动重试",
                    queryTimeout.TotalSeconds);
                return;
            }

            if (latest is null)
            {
                logger.LogWarning("未在指定前缀下找到符合命名规则的 zip/7z 对象");
                return;
            }

            logger.LogInformation(
                "最高版本对象: Key={Key}, Version={Version}, Compression={Compression}, Size={Size}, LastModified={LastModified}",
                latest.Key,
                latest.VersionText,
                latest.Compression,
                latest.Size,
                latest.LastModified);

            if (objectDownloader.IsAlreadyDownloaded(latest))
            {
                logger.LogInformation(
                    "本地已记录该版本且文件完整，无需下载: Version={Version}",
                    latest.VersionText);
                return;
            }

            var recordedVersion = objectDownloader.ReadRecordedVersion();
            logger.LogInformation(
                "检测到版本变化（升级或回滚），开始下载: 本地记录={RecordedVersion}, 远端最高={LatestVersion}",
                recordedVersion ?? "(无)",
                latest.VersionText);

            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            downloadCts.CancelAfter(downloadTimeout);

            string archivePath;
            try
            {
                archivePath = await objectDownloader.DownloadAsync(latest, downloadCts.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // 下载超时：放弃本次下载，不进行重试，等待下一个查询周期。
                logger.LogWarning(
                    "下载 S3 对象超时（{Timeout} 秒），放弃本次下载，不自动重试: Key={Key}",
                    downloadTimeout.TotalSeconds,
                    latest.Key);
                return;
            }

            await archiveExtractor.ExtractAsync(archivePath, latest.VersionText, stoppingToken);
            await serviceInstaller.EnsureServiceCreatedAsync(latest.VersionText, stoppingToken);
        }
    }
}
