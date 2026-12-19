using Microsoft.Extensions.Options;
using ServiceBootDaemon.Models;
using ServiceBootDaemon.Options;
using ServiceBootDaemon.Services;

namespace ServiceBootDaemon
{
    public class PackageMonitorWorker(
        ILogger<PackageMonitorWorker> logger,
        S3ObjectLocator objectLocator,
        S3ObjectDownloader objectDownloader,
        ArchiveExtractor archiveExtractor,
        ServiceInstaller serviceInstaller,
        S3CircuitBreaker circuitBreaker,
        IOptions<S3Options> options,
        IOptions<PackageMonitorOptions> packageMonitorOptions) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!packageMonitorOptions.Value.Enabled)
            {
                logger.LogInformation(
                    "PackageMonitorWorker 已禁用（PackageMonitor:Enabled=false），跳过 S3 查询、下载与部署");
                return;
            }

            var settings = options.Value;
            var queryInterval = TimeSpan.FromSeconds(settings.PollIntervalSeconds);
            var queryTimeout = TimeSpan.FromSeconds(settings.QueryTimeoutSeconds);
            var downloadTimeout = TimeSpan.FromSeconds(settings.DownloadTimeoutSeconds);

            using var timer = new PeriodicTimer(queryInterval);

            while (!stoppingToken.IsCancellationRequested)
            {
                if (circuitBreaker.ShouldSkip(out var remaining))
                {
                    logger.LogWarning(
                        "S3 熔断器已打开，跳过本轮查询，剩余 {Seconds} 秒",
                        Math.Ceiling(remaining.TotalSeconds));
                }
                else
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
                            "处理 S3 对象或更新服务失败，等待下个查询周期（{Seconds} 秒后）",
                            queryInterval.TotalSeconds);
                    }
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
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // 查询超时：放弃本次查询，不进行重试，等待下一个查询周期。
                circuitBreaker.RecordFailure();
                logger.LogWarning(
                    "查询 S3 对象超时（{Timeout} 秒），连续失败 {Failures}/{Threshold} 次，放弃本次查询，不自动重试",
                    queryTimeout.TotalSeconds,
                    circuitBreaker.ConsecutiveFailures,
                    circuitBreaker.FailureThreshold);
                return;
            }
            catch (Exception ex)
            {
                circuitBreaker.RecordFailure();
                logger.LogError(
                    ex,
                    "查询 S3 对象失败，连续失败 {Failures}/{Threshold} 次，等待下个查询周期",
                    circuitBreaker.ConsecutiveFailures,
                    circuitBreaker.FailureThreshold);
                return;
            }

            if (latest is null)
            {
                circuitBreaker.RecordSuccess();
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

            var deployedVersion = objectDownloader.ReadDeployedVersion();
            var alreadyDownloaded = objectDownloader.IsAlreadyDownloaded(latest);
            var extractDirectory = archiveExtractor.ResolveExtractDirectory(latest.VersionText);

            if (alreadyDownloaded
                && string.Equals(deployedVersion, latest.VersionText, StringComparison.Ordinal)
                && Directory.Exists(extractDirectory))
            {
                circuitBreaker.RecordSuccess();
                logger.LogInformation(
                    "本地已下载并部署该版本且文件完整，无需处理: Version={Version}",
                    latest.VersionText);
                return;
            }

            var recordedVersion = objectDownloader.ReadRecordedVersion();
            if (alreadyDownloaded)
            {
                // 下载成功但解压/服务创建失败（或部署记录缺失、解压目录丢失）时，
                // 下一周期继续尝试解压与部署，而不是因为已下载而永久跳过。
                logger.LogInformation(
                    "版本 {Version} 已下载但尚未部署成功或解压目录缺失，跳过网络下载并重试部署: DeployedVersion={DeployedVersion}, ExtractDirectory={ExtractDirectory}",
                    latest.VersionText,
                    deployedVersion ?? "(无)",
                    extractDirectory);
            }
            else
            {
                logger.LogInformation(
                    "检测到版本变化（升级或回滚），开始下载: 本地记录={RecordedVersion}, 远端最高={LatestVersion}",
                    recordedVersion ?? "(无)",
                    latest.VersionText);
            }

            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            downloadCts.CancelAfter(downloadTimeout);

            string archivePath;
            try
            {
                archivePath = await objectDownloader.DownloadAsync(latest, downloadCts.Token);
                circuitBreaker.RecordSuccess();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // 下载超时：放弃本次下载，不进行重试，等待下一个查询周期。
                circuitBreaker.RecordFailure();
                logger.LogWarning(
                    "下载 S3 对象超时（{Timeout} 秒），连续失败 {Failures}/{Threshold} 次，放弃本次下载，不自动重试: Key={Key}",
                    downloadTimeout.TotalSeconds,
                    circuitBreaker.ConsecutiveFailures,
                    circuitBreaker.FailureThreshold,
                    latest.Key);
                return;
            }
            catch (Exception ex)
            {
                circuitBreaker.RecordFailure();
                logger.LogError(
                    ex,
                    "下载 S3 对象失败，连续失败 {Failures}/{Threshold} 次，等待下个查询周期: Key={Key}",
                    circuitBreaker.ConsecutiveFailures,
                    circuitBreaker.FailureThreshold,
                    latest.Key);
                return;
            }

            try
            {
                await archiveExtractor.ExtractAsync(archivePath, latest.VersionText, stoppingToken);

                bool serviceReady = await serviceInstaller.EnsureServiceCreatedAsync(
                    latest.VersionText,
                    deployedVersion,
                    stoppingToken);

                if (serviceReady)
                {
                    objectDownloader.MarkVersionAsDeployed(latest.VersionText);
                    logger.LogInformation(
                        "已记录当前部署的服务版本: Version={Version}",
                        latest.VersionText);
                }
                else
                {
                    logger.LogWarning(
                        "版本 {Version} 安装服务未完成，已保留或回退到之前的版本，当前部署版本记录保持不变: DeployedVersion={DeployedVersion}",
                        latest.VersionText,
                        objectDownloader.ReadDeployedVersion() ?? "(无)");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "解压或创建服务失败，等待下个查询周期: Version={Version}",
                    latest.VersionText);
            }
        }
    }
}
