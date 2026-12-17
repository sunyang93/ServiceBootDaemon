using Microsoft.Extensions.Options;
using ServiceBootDaemon.Options;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace ServiceBootDaemon.Services
{
    public sealed class ArchiveExtractor(
        IHostEnvironment environment,
        IOptions<ServiceOptions> options,
        ILogger<ArchiveExtractor> logger)
    {
        /// <summary>
        /// 按版本号返回解压目录（Service:Directory/版本号），
        /// 使不同版本解压到各自独立的文件夹，避免覆盖正在运行的旧版本文件。
        /// </summary>
        public string ResolveExtractDirectory(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                throw new ArgumentException("版本号不能为空。", nameof(version));
            }

            var configured = options.Value.Directory;
            if (string.IsNullOrWhiteSpace(configured))
            {
                configured = "Service";
            }

            var rootDirectory = Path.IsPathRooted(configured)
                ? Path.GetFullPath(configured)
                : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configured));

            var versionDirectory = Path.GetFullPath(Path.Combine(rootDirectory, version));
            var rootWithSeparator = rootDirectory.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!versionDirectory.StartsWith(rootWithSeparator, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"非法的版本目录名: {version}");
            }

            return versionDirectory;
        }

        public async Task ExtractAsync(
            string archivePath,
            string version,
            CancellationToken cancellationToken)
        {
            var extractDirectory = ResolveExtractDirectory(version);
            Directory.CreateDirectory(extractDirectory);

            await Task.Run(
                () => ExtractCore(archivePath, extractDirectory, cancellationToken),
                cancellationToken);

            logger.LogInformation(
                "压缩包解压完成: Archive={Archive}, Version={Version}, Directory={Directory}",
                archivePath,
                version,
                extractDirectory);
        }

        private void ExtractCore(string archivePath, string extractDirectory, CancellationToken cancellationToken)
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var destinationRoot = Path.GetFullPath(extractDirectory);
            var destinationRootWithSeparator = destinationRoot.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            // SharpCompress 支持 zip 和 7z 等格式，根据文件内容自动识别。
            using var archive = ArchiveFactory.OpenArchive(archivePath, new ReaderOptions());

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(entry.Key))
                {
                    continue;
                }

                var relativePath = entry.Key
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar);
                var targetPath = Path.GetFullPath(Path.Combine(destinationRoot, relativePath));

                // 防止压缩包内路径穿越（如 ../）写出目标目录之外。
                if (!targetPath.StartsWith(destinationRootWithSeparator, comparison))
                {
                    logger.LogWarning("跳过非法压缩包路径: Entry={Entry}", entry.Key);
                    continue;
                }

                if (entry.IsDirectory)
                {
                    Directory.CreateDirectory(targetPath);
                    continue;
                }

                var targetDirectory = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDirectory))
                {
                    Directory.CreateDirectory(targetDirectory);
                }

                using var input = entry.OpenEntryStream();
                using var output = new FileStream(
                    targetPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None);

                input.CopyTo(output);
            }
        }
    }
}
