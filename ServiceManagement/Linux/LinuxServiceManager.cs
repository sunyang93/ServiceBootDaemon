using System.Runtime.Versioning;
using System.Text;

namespace ServiceManagement.Linux;

/// <summary>
/// Linux implementation backed by systemd over D-Bus.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxServiceManager : IServiceManager
{
    private readonly bool _userScope;
    private readonly Task<SystemdClient> _clientTask;

    public LinuxServiceManager(bool userScope)
    {
        _userScope = userScope;
        _clientTask = SystemdClient.ConnectAsync(userScope);
    }

    public string Platform => _userScope ? "Linux systemd (用户实例)" : "Linux systemd (系统实例)";

    public bool SupportsEnabledState => true;

    private string UnitDirectory
    {
        get
        {
            if (_userScope)
            {
                string configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
                return Path.Combine(configHome, "systemd", "user");
            }

            return "/etc/systemd/system";
        }
    }

    public async Task<IReadOnlyList<ServiceInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<UnitEntry> units = await client.ListUnitsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<string, string> unitFiles =
            await client.ListUnitFilesAsync(cancellationToken).ConfigureAwait(false);

        var services = new List<ServiceInfo>();
        foreach (UnitEntry unit in units)
        {
            if (!unit.Name.EndsWith(SystemdUnitFile.ServiceSuffix, StringComparison.Ordinal))
            {
                continue;
            }

            string? unitFileState = FindUnitFileState(unitFiles, unit.Name);
            services.Add(new ServiceInfo
            {
                Name = unit.Name,
                Description = unit.Description,
                State = MapState(unit.ActiveState),
                SubState = unit.SubState,
                StartMode = MapStartMode(unitFileState),
                UnitFileState = unitFileState,
                Enabled = IsEnabled(unitFileState),
            });
        }

        return services;
    }

    public async Task<ServiceInfo?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        string unitName = SystemdUnitFile.NormalizeServiceName(name);

        UnitStatus? status = await client.GetUnitStatusAsync(unitName, cancellationToken).ConfigureAwait(false);
        if (status is null)
        {
            return null;
        }

        string? unitFileState = await client
            .TryGetUnitFileStateAsync(unitName, cancellationToken)
            .ConfigureAwait(false);

        (string? execStart, string? user) = SystemdUnitFile.ReadServiceSection(status.FragmentPath);

        return new ServiceInfo
        {
            Name = unitName,
            Description = status.Description,
            State = MapState(status.ActiveState),
            SubState = status.SubState,
            StartMode = MapStartMode(unitFileState),
            UnitFileState = unitFileState,
            Enabled = IsEnabled(unitFileState),
            ProcessId = status.MainPid == 0 ? null : (int)status.MainPid,
            BinaryPath = execStart,
            AccountName = user,
            FilePath = string.IsNullOrWhiteSpace(status.FragmentPath) ? null : status.FragmentPath,
        };
    }

    public async Task<ServiceInfo> CreateAsync(ServiceCreateOptions options, CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        string unitName = SystemdUnitFile.NormalizeServiceName(options.Name);
        string unitDirectory = UnitDirectory;
        string unitPath = Path.Combine(unitDirectory, unitName);

        if (File.Exists(unitPath))
        {
            throw new ServiceManagerException($"单元文件 {unitPath} 已存在。");
        }

        string content = SystemdUnitFile.Build(options, _userScope);

        try
        {
            Directory.CreateDirectory(unitDirectory);
            await File.WriteAllTextAsync(unitPath, content, new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ServiceManagerException(
                $"没有权限写入 {unitPath}。请以 root 身份运行（sudo）或使用 --user。",
                ex);
        }
        catch (IOException ex)
        {
            throw new ServiceManagerException($"无法写入单元文件 {unitPath}: {ex.Message}", ex);
        }

        try
        {
            await client.ReloadAsync(cancellationToken).ConfigureAwait(false);

            if (options.StartMode is ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayed)
            {
                await client.EnableAsync(unitName, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            TryDelete(unitPath);
            throw;
        }

        return await GetAsync(unitName, cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceManagerException($"单元 '{unitName}' 创建后无法查询。");
    }

    public async Task DeleteAsync(string name, bool force = false, CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        string unitName = SystemdUnitFile.NormalizeServiceName(name);

        ServiceInfo? service = await GetAsync(unitName, cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceManagerException($"服务 '{unitName}' 不存在。");

        if (!force)
        {
            if (service.State is ServiceRunState.Running or ServiceRunState.StartPending)
            {
                await client.StopUnitAsync(unitName, TimeSpan.FromSeconds(30), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (service.Enabled == true)
            {
                await client.DisableAsync(unitName, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            try
            {
                await client.StopUnitAsync(unitName, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceManagerException)
            {
                // ignored in force mode
            }

            try
            {
                await client.DisableAsync(unitName, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // ignored in force mode
            }
        }

        string? unitPath = service.FilePath;
        if (string.IsNullOrWhiteSpace(unitPath))
        {
            if (!force)
            {
                throw new ServiceManagerException(
                    $"服务 '{unitName}' 没有对应的单元文件（可能是运行时生成的单元），可使用 --force 尝试移除。");
            }

            return;
        }

        if (!IsManagedUnitPath(unitPath) && !force)
        {
            throw new ServiceManagerException(
                $"单元文件 {unitPath} 由软件包管理，拒绝删除。如确认要删除请使用 --force。");
        }

        try
        {
            File.Delete(unitPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ServiceManagerException($"无法删除单元文件 {unitPath}: {ex.Message}", ex);
        }

        await client.ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StartAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        await client.StartUnitAsync(SystemdUnitFile.NormalizeServiceName(name), timeout, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task StopAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        await client.StopUnitAsync(SystemdUnitFile.NormalizeServiceName(name), timeout, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RestartAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        await client.RestartUnitAsync(SystemdUnitFile.NormalizeServiceName(name), timeout, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetEnabledAsync(string name, bool enabled, CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        string unitName = SystemdUnitFile.NormalizeServiceName(name);

        try
        {
            if (enabled)
            {
                await client.EnableAsync(unitName, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await client.DisableAsync(unitName, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Tmds.DBus.Protocol.DBusErrorReplyException ex)
        {
            throw new ServiceManagerException(
                $"无法{(enabled ? "启用" : "禁用")}单元 '{unitName}': {ex.ErrorName} {ex.ErrorMessage}",
                ex);
        }
    }

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        SystemdClient client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        await client.ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SystemdClient> GetClientAsync(CancellationToken cancellationToken) =>
        await _clientTask.WaitAsync(cancellationToken).ConfigureAwait(false);

    private bool IsManagedUnitPath(string path)
    {
        string directory = UnitDirectory.TrimEnd('/');
        return path.StartsWith(directory + "/", StringComparison.Ordinal);
    }

    private static string? FindUnitFileState(IReadOnlyDictionary<string, string> unitFiles, string unitName)
    {
        foreach (KeyValuePair<string, string> file in unitFiles)
        {
            if (file.Key.EndsWith("/" + unitName, StringComparison.Ordinal))
            {
                return file.Value;
            }
        }

        return null;
    }

    private static bool? IsEnabled(string? unitFileState) => unitFileState switch
    {
        null => null,
        "enabled" or "enabled-runtime" or "linked" or "linked-runtime" or "alias" => true,
        _ => false,
    };

    private static ServiceStartMode MapStartMode(string? unitFileState) => unitFileState switch
    {
        "enabled" or "enabled-runtime" or "linked" or "linked-runtime" => ServiceStartMode.Automatic,
        "masked" or "masked-runtime" => ServiceStartMode.Disabled,
        "static" or "indirect" or "generated" or "transient" => ServiceStartMode.Manual,
        "disabled" => ServiceStartMode.Manual,
        _ => ServiceStartMode.Unknown,
    };

    private static ServiceRunState MapState(string activeState) => activeState switch
    {
        "active" or "reloading" => ServiceRunState.Running,
        "inactive" => ServiceRunState.Stopped,
        "failed" => ServiceRunState.Failed,
        "activating" => ServiceRunState.StartPending,
        "deactivating" => ServiceRunState.StopPending,
        _ => ServiceRunState.Unknown,
    };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // best effort rollback
        }
    }
}
