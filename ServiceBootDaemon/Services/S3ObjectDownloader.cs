using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using ServiceBootDaemon.Models;
using ServiceBootDaemon.Options;

namespace ServiceBootDaemon.Services
{
    public sealed class S3ObjectDownloader(
        IAmazonS3 s3Client,
        IHostEnvironment environment,
        IOptions<S3Options> s3Options,
        IOptions<PackageOptions> packageOptions,
        ILogger<S3ObjectDownloader> logger)
    {
        private const string VersionRecordFileName = ".latest-version";
        private const string DeployedVersionRecordFileName = ".deployed-version";

        public string ResolveDownloadDirectory()
        {
            var configured = packageOptions.Value.Directory;
            if (string.IsNullOrWhiteSpace(configured))
            {
                configured = "Package";
            }

            return Path.IsPathRooted(configured)
                ? Path.GetFullPath(configured)
                : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configured));
        }

        /// <summary>
        /// 本地记录的版本号与查询到的版本号一致，且对应文件存在、大小一致时，视为已下载。
        /// 这里只做“是否相同”的判断，不做大小比较，因此远端回滚到更低版本时
        /// （版本号不同）同样会触发下载。
        /// </summary>
        public bool IsAlreadyDownloaded(ArtifactObject artifact)
        {
            var recordedVersion = ReadRecordedVersion();
            if (!string.Equals(recordedVersion, artifact.VersionText, StringComparison.Ordinal))
            {
                return false;
            }

            var destinationPath = GetDestinationPath(artifact);
            return File.Exists(destinationPath) &&
                   new FileInfo(destinationPath).Length == artifact.Size;
        }

        public string? ReadRecordedVersion()
        {
            return ReadVersionRecord(VersionRecordFileName);
        }

        /// <summary>
        /// 读取当前已成功部署的服务版本号；从未成功部署过时返回 null。
        /// </summary>
        public string? ReadDeployedVersion()
        {
            return ReadVersionRecord(DeployedVersionRecordFileName);
        }

        /// <summary>
        /// 仅在服务成功创建并启动后调用，记录当前部署的服务版本号。
        /// </summary>
        public void MarkVersionAsDeployed(string version)
        {
            try
            {
                var directory = ResolveDownloadDirectory();
                Directory.CreateDirectory(directory);
                SaveVersionRecord(version, directory, DeployedVersionRecordFileName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(
                    ex,
                    "写入当前部署版本记录失败: Version={Version}, Directory={Directory}",
                    version,
                    ResolveDownloadDirectory());
            }
        }

        public async Task<string> DownloadAsync(ArtifactObject artifact, CancellationToken cancellationToken)
        {
            var directory = ResolveDownloadDirectory();
            Directory.CreateDirectory(directory);

            var destinationPath = GetDestinationPath(artifact);

            if (File.Exists(destinationPath) &&
                new FileInfo(destinationPath).Length == artifact.Size)
            {
                logger.LogInformation("本地文件已存在且大小一致，跳过下载: {Path}", destinationPath);
                SaveRecordedVersion(artifact.VersionText, directory);
                return destinationPath;
            }

            var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using var response = await s3Client.GetObjectAsync(
                    new GetObjectRequest
                    {
                        BucketName = s3Options.Value.Bucket,
                        Key = artifact.Key,
                    },
                    cancellationToken);

                await using (var fileStream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true))
                {
                    await response.ResponseStream.CopyToAsync(fileStream, cancellationToken);
                }

                File.Move(tempPath, destinationPath, overwrite: true);

                // 文件下载完成后再记录版本号，失败/超时时不会写入记录。
                SaveRecordedVersion(artifact.VersionText, directory);

                logger.LogInformation(
                    "对象下载完成: Key={Key}, Version={Version}, Path={Path}",
                    artifact.Key,
                    artifact.VersionText,
                    destinationPath);

                return destinationPath;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (IOException ex)
                    {
                        logger.LogWarning(ex, "清理临时文件失败: {Path}", tempPath);
                    }
                }
            }
        }

        private string GetDestinationPath(ArtifactObject artifact)
        {
            var fileName = Path.GetFileName(artifact.Key);
            return Path.Combine(ResolveDownloadDirectory(), fileName);
        }

        private string? ReadVersionRecord(string fileName)
        {
            var recordPath = Path.Combine(ResolveDownloadDirectory(), fileName);
            if (!File.Exists(recordPath))
            {
                return null;
            }

            var content = File.ReadAllText(recordPath).Trim();
            return string.IsNullOrEmpty(content) ? null : content;
        }

        private void SaveRecordedVersion(string version, string directory)
        {
            SaveVersionRecord(version, directory, VersionRecordFileName);
        }

        private void SaveVersionRecord(string version, string directory, string fileName)
        {
            var recordPath = Path.Combine(directory, fileName);
            var tempPath = $"{recordPath}.{Guid.NewGuid():N}.tmp";

            try
            {
                File.WriteAllText(tempPath, version);
                File.Move(tempPath, recordPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (IOException ex)
                    {
                        logger.LogWarning(ex, "清理版本记录临时文件失败: {Path}", tempPath);
                    }
                }
            }
        }
    }
}
