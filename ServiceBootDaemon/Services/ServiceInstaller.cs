using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ServiceBootDaemon.Options;
using ServiceManagement;

namespace ServiceBootDaemon.Services
{
    public sealed class ServiceInstaller(
        IHostEnvironment environment,
        ArchiveExtractor archiveExtractor,
        IOptions<ServiceManagementOptions> managementOptions,
        ILogger<ServiceInstaller> logger)
    {
        private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

        // 更新流程与巡检流程可能同时操作同一个服务，串行化避免删除/创建/启动相互干扰。
        private readonly SemaphoreSlim serviceOperationLock = new(1, 1);

        public async Task<bool> EnsureServiceCreatedAsync(
            string version,
            string? previousVersion,
            CancellationToken cancellationToken)
        {
            await serviceOperationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await EnsureServiceCreatedCoreAsync(version, previousVersion, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                serviceOperationLock.Release();
            }
        }

        private async Task<bool> EnsureServiceCreatedCoreAsync(
            string version,
            string? previousVersion,
            CancellationToken cancellationToken)
        {
            var extractDirectory = archiveExtractor.ResolveExtractDirectory(version);
            if (!Directory.Exists(extractDirectory))
            {
                logger.LogWarning("解压目录不存在，无法查找可执行文件: {Directory}", extractDirectory);
                return false;
            }

            var platformOptions = managementOptions.Value.GetForCurrentPlatform();
            var isWindows = OperatingSystem.IsWindows();
            var executablePath = FindExecutable(extractDirectory, platformOptions, isWindows);

            if (executablePath is null)
            {
                logger.LogWarning(
                    "未在解压目录中找到可执行文件，跳过更新 BinaryPath 与创建服务: Directory={Directory}",
                    extractDirectory);
                return false;
            }

            if (!isWindows)
            {
                EnsureExecutablePermission(executablePath);
            }

            // 在修改配置前记录可用于回滚的上一个版本可执行文件。
            string? rollbackBinaryPath = ResolveRollbackBinaryPath(
                platformOptions,
                previousVersion,
                isWindows);

            WriteBinaryPathToAppSettings(executablePath);
            // 同步更新当前进程内存中的配置，保证本次创建服务使用新的路径。
            platformOptions.BinaryPath = executablePath;

            logger.LogInformation(
                "已更新 appsettings.json 中 {Platform}.BinaryPath={BinaryPath}",
                isWindows ? "ServiceManagement:Windows" : "ServiceManagement:Linux",
                executablePath);

            IServiceManager serviceManager = ServiceManagerFactory.Create(platformOptions.UserScope);
            ServiceCreateOptions createOptions = platformOptions.ToCreateOptions();

            try
            {
                ServiceInfo? existing = await serviceManager.GetAsync(createOptions.Name, cancellationToken)
                    .ConfigureAwait(false);

                if (existing is not null)
                {
                    logger.LogInformation("服务 '{Name}' 已存在，先删除后重新创建。", createOptions.Name);
                    await serviceManager.DeleteAsync(createOptions.Name, force: true, cancellationToken)
                        .ConfigureAwait(false);
                }

                ServiceInfo created = await serviceManager.CreateAsync(createOptions, cancellationToken)
                    .ConfigureAwait(false);

                logger.LogInformation(
                    "服务 '{Name}' 已创建: StartMode={StartMode}, BinaryPath={BinaryPath}",
                    created.Name,
                    createOptions.StartMode,
                    createOptions.BinaryPath);

                if (createOptions.StartAfterCreate)
                {
                    await serviceManager.StartAsync(created.Name, StartTimeout, cancellationToken)
                        .ConfigureAwait(false);

                    logger.LogInformation("服务 '{Name}' 已启动。", created.Name);
                }

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "创建或启动服务 '{Name}' 失败（Windows 需要管理员权限，Linux 需要 root 或可用的 systemd 会话），开始回滚到上一个版本",
                    createOptions.Name);

                await RollbackServiceAsync(
                        serviceManager,
                        platformOptions,
                        rollbackBinaryPath,
                        cancellationToken)
                    .ConfigureAwait(false);

                return false;
            }
        }

        private string? ResolveRollbackBinaryPath(
            PlatformServiceOptions platformOptions,
            string? previousVersion,
            bool isWindows)
        {
            // 优先使用当前配置中已存在、仍在运行的上一个版本可执行文件。
            if (!string.IsNullOrWhiteSpace(platformOptions.BinaryPath)
                && File.Exists(platformOptions.BinaryPath))
            {
                return Path.GetFullPath(platformOptions.BinaryPath);
            }

            // 配置路径缺失时，尝试从上一个版本目录中查找。
            if (!string.IsNullOrWhiteSpace(previousVersion))
            {
                try
                {
                    string previousDirectory = archiveExtractor.ResolveExtractDirectory(previousVersion);
                    if (Directory.Exists(previousDirectory))
                    {
                        return FindExecutable(previousDirectory, platformOptions, isWindows);
                    }
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException
                    or InvalidOperationException
                    or ArgumentException)
                {
                    logger.LogWarning(
                        ex,
                        "解析上一个版本目录失败，无法通过版本目录回滚: PreviousVersion={PreviousVersion}",
                        previousVersion);
                }
            }

            return null;
        }

        private async Task RollbackServiceAsync(
            IServiceManager serviceManager,
            PlatformServiceOptions platformOptions,
            string? rollbackBinaryPath,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(rollbackBinaryPath) || !File.Exists(rollbackBinaryPath))
            {
                logger.LogError(
                    "无法回滚服务 '{Name}'：未找到上一个版本的可执行文件。",
                    platformOptions.Name);
                return;
            }

            logger.LogWarning(
                "开始将服务 '{Name}' 回滚到上一个版本: BinaryPath={BinaryPath}",
                platformOptions.Name,
                rollbackBinaryPath);

            platformOptions.BinaryPath = rollbackBinaryPath;
            try
            {
                WriteBinaryPathToAppSettings(rollbackBinaryPath);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException
                or InvalidOperationException)
            {
                logger.LogError(ex, "回滚 appsettings.json 中的 BinaryPath 失败");
            }

            if (!OperatingSystem.IsWindows())
            {
                EnsureExecutablePermission(rollbackBinaryPath);
            }

            try
            {
                ServiceInfo? existing = await serviceManager.GetAsync(platformOptions.Name, cancellationToken)
                    .ConfigureAwait(false);

                if (existing is not null)
                {
                    await serviceManager.DeleteAsync(platformOptions.Name, force: true, cancellationToken)
                        .ConfigureAwait(false);
                }

                ServiceCreateOptions rollbackOptions = platformOptions.ToCreateOptions();
                ServiceInfo recreated = await serviceManager.CreateAsync(rollbackOptions, cancellationToken)
                    .ConfigureAwait(false);

                logger.LogInformation(
                    "服务 '{Name}' 已回滚到上一个版本: BinaryPath={BinaryPath}",
                    recreated.Name,
                    rollbackBinaryPath);

                try
                {
                    await serviceManager.StartAsync(recreated.Name, StartTimeout, cancellationToken)
                        .ConfigureAwait(false);

                    logger.LogInformation("回滚后的服务 '{Name}' 已启动。", recreated.Name);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception startEx)
                {
                    logger.LogError(
                        startEx,
                        "服务 '{Name}' 已回滚创建，但启动失败",
                        recreated.Name);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "回滚服务 '{Name}' 失败",
                    platformOptions.Name);
            }
        }

        /// <summary>
        /// 巡检当前平台配置的服务：未安装则创建，已安装但未运行则启动。
        /// </summary>
        public async Task EnsureServiceRunningAsync(CancellationToken cancellationToken)
        {
            await serviceOperationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureServiceRunningCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                serviceOperationLock.Release();
            }
        }

        private async Task EnsureServiceRunningCoreAsync(CancellationToken cancellationToken)
        {
            var platformOptions = managementOptions.Value.GetForCurrentPlatform();
            IServiceManager serviceManager = ServiceManagerFactory.Create(platformOptions.UserScope);

            try
            {
                ServiceInfo? existing = await serviceManager.GetAsync(platformOptions.Name, cancellationToken)
                    .ConfigureAwait(false);

                if (existing is null)
                {
                    await CreateMissingServiceAsync(serviceManager, platformOptions, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (existing.State == ServiceRunState.Running)
                {
                    logger.LogDebug("服务 '{Name}' 运行正常。", existing.Name);
                    return;
                }

                if (existing.State is ServiceRunState.StartPending
                    or ServiceRunState.ContinuePending
                    or ServiceRunState.StopPending)
                {
                    logger.LogInformation(
                        "服务 '{Name}' 正在切换状态（{State}），等待下次巡检。",
                        existing.Name,
                        existing.State);
                    return;
                }

                logger.LogWarning(
                    "服务 '{Name}' 当前状态为 {State}，尝试启动。",
                    existing.Name,
                    existing.State);

                await serviceManager.StartAsync(existing.Name, StartTimeout, cancellationToken)
                    .ConfigureAwait(false);

                logger.LogInformation("服务 '{Name}' 已启动。", existing.Name);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "巡检或启动服务 '{Name}' 失败（Windows 需要管理员权限，Linux 需要 root 或可用的 systemd 会话）",
                    platformOptions.Name);
            }
        }

        private async Task CreateMissingServiceAsync(
            IServiceManager serviceManager,
            PlatformServiceOptions platformOptions,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(platformOptions.BinaryPath)
                || !File.Exists(platformOptions.BinaryPath))
            {
                logger.LogWarning(
                    "服务 '{Name}' 未安装，但配置的可执行文件不存在，无法创建服务: BinaryPath={BinaryPath}",
                    platformOptions.Name,
                    platformOptions.BinaryPath);
                return;
            }

            logger.LogInformation("服务 '{Name}' 未安装，开始创建。", platformOptions.Name);

            ServiceCreateOptions createOptions = platformOptions.ToCreateOptions();
            ServiceInfo created = await serviceManager.CreateAsync(createOptions, cancellationToken)
                .ConfigureAwait(false);

            logger.LogInformation(
                "服务 '{Name}' 已创建: StartMode={StartMode}, BinaryPath={BinaryPath}",
                created.Name,
                createOptions.StartMode,
                createOptions.BinaryPath);

            await serviceManager.StartAsync(created.Name, StartTimeout, cancellationToken)
                .ConfigureAwait(false);

            logger.LogInformation("服务 '{Name}' 已启动。", created.Name);
        }

        private static string? FindExecutable(
            string extractDirectory,
            PlatformServiceOptions platformOptions,
            bool isWindows)
        {
            var candidates = Directory
                .EnumerateFiles(extractDirectory, "*", SearchOption.AllDirectories)
                .Where(path => IsExecutableFile(path, isWindows))
                .OrderBy(path => GetRelativeDepth(extractDirectory, path))
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (candidates.Count == 0)
            {
                return null;
            }

            var preferredNames = new List<string>();
            if (!string.IsNullOrWhiteSpace(platformOptions.Name))
            {
                preferredNames.Add(isWindows ? platformOptions.Name + ".exe" : platformOptions.Name);
                preferredNames.Add(platformOptions.Name);
            }

            if (!string.IsNullOrWhiteSpace(platformOptions.BinaryPath))
            {
                string configuredFileName = Path.GetFileName(platformOptions.BinaryPath);
                if (!string.IsNullOrWhiteSpace(configuredFileName))
                {
                    preferredNames.Add(configuredFileName);
                }
            }

            foreach (string name in preferredNames)
            {
                string? match = candidates.FirstOrDefault(path =>
                    string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));

                if (match is not null)
                {
                    return Path.GetFullPath(match);
                }
            }

            return Path.GetFullPath(candidates[0]);
        }

        private static bool IsExecutableFile(string path, bool isWindows)
        {
            if (OperatingSystem.IsWindows())
            {
                return string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
            }

            if (!OperatingSystem.IsLinux())
            {
                return false;
            }

            try
            {
                UnixFileMode mode = File.GetUnixFileMode(path);
                if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                {
                    return true;
                }

                Span<byte> header = stackalloc byte[4];
                using FileStream stream = File.OpenRead(path);
                int read = stream.Read(header);
                if (read >= 4 &&
                    header[0] == 0x7F && header[1] == (byte)'E' &&
                    header[2] == (byte)'L' && header[3] == (byte)'F')
                {
                    return true;
                }

                return read >= 2 && header[0] == (byte)'#' && header[1] == (byte)'!';
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static void EnsureExecutablePermission(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                UnixFileMode mode = File.GetUnixFileMode(path);
                mode |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(path, mode);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // 权限设置失败不阻止后续流程，systemd 启动时会暴露问题。
            }
        }

        private static int GetRelativeDepth(string root, string path)
        {
            string relative = Path.GetRelativePath(root, path);
            return relative.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);
        }

        private void WriteBinaryPathToAppSettings(string binaryPath)
        {
            string appSettingsPath = Path.Combine(environment.ContentRootPath, "appsettings.json");
            if (!File.Exists(appSettingsPath))
            {
                throw new FileNotFoundException("未找到 appsettings.json。", appSettingsPath);
            }

            string json = File.ReadAllText(appSettingsPath);
            var parseOptions = new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            };

            JsonObject root = JsonNode.Parse(json, documentOptions: parseOptions) as JsonObject
                ?? throw new InvalidOperationException("appsettings.json 根节点必须是 JSON 对象。");

            if (root[ServiceManagementOptions.SectionName] is not JsonObject managementNode)
            {
                managementNode = new JsonObject();
                root[ServiceManagementOptions.SectionName] = managementNode;
            }

            string platformKey = OperatingSystem.IsWindows() ? "Windows" : "Linux";
            if (managementNode[platformKey] is not JsonObject platformNode)
            {
                platformNode = new JsonObject();
                managementNode[platformKey] = platformNode;
            }

            platformNode["BinaryPath"] = binaryPath;

            var writeOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };

            string tempPath = $"{appSettingsPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(
                    tempPath,
                    root.ToJsonString(writeOptions) + Environment.NewLine,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, appSettingsPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }
    }
}
