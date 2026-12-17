using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Vanara.PInvoke;
using static Vanara.PInvoke.AdvApi32;

namespace ServiceManagement.Windows;

/// <summary>
/// Windows implementation backed by the Service Control Manager (advapi32).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsServiceManager : IServiceManager
{
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceNotActive = 1062;

    private const ServiceAccessTypes QueryAndControl =
        ServiceAccessTypes.SERVICE_QUERY_CONFIG |
        ServiceAccessTypes.SERVICE_QUERY_STATUS |
        ServiceAccessTypes.SERVICE_START |
        ServiceAccessTypes.SERVICE_STOP |
        ServiceAccessTypes.SERVICE_ENUMERATE_DEPENDENTS;

    private const ServiceAccessTypes QueryOnly =
        ServiceAccessTypes.SERVICE_QUERY_CONFIG |
        ServiceAccessTypes.SERVICE_QUERY_STATUS |
        ServiceAccessTypes.SERVICE_ENUMERATE_DEPENDENTS;

    private const ServiceAccessTypes QueryAndChange =
        QueryAndControl | ServiceAccessTypes.SERVICE_CHANGE_CONFIG;

    public string Platform => "Windows 服务控制管理器 (SCM)";

    public bool SupportsEnabledState => false;

    public Task<IReadOnlyList<ServiceInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<ServiceInfo>>(() =>
        {
            using SafeSC_HANDLE scm = OpenScm(
                ScManagerAccessTypes.SC_MANAGER_CONNECT | ScManagerAccessTypes.SC_MANAGER_ENUMERATE_SERVICE);

            var services = new List<ServiceInfo>();
            foreach (ENUM_SERVICE_STATUS_PROCESS entry in AdvApi32.EnumServicesStatusEx(
                         scm,
                         ServiceTypes.SERVICE_WIN32,
                         SERVICE_STATE.SERVICE_STATE_ALL,
                         null))
            {
                cancellationToken.ThrowIfCancellationRequested();

                SERVICE_STATUS_PROCESS status = entry.ServiceStatusProcess;
                ServiceStartMode startMode = QueryStartMode(scm, entry.lpServiceName);

                services.Add(new ServiceInfo
                {
                    Name = entry.lpServiceName,
                    DisplayName = entry.lpDisplayName,
                    State = MapState(status.dwCurrentState),
                    StartMode = startMode,
                    ProcessId = status.dwProcessId == 0 ? null : (int)status.dwProcessId,
                    Enabled = startMode is ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayed,
                });
            }

            return services;
        }, cancellationToken);
    }

    public Task<ServiceInfo?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => GetCore(name), cancellationToken);
    }

    public Task<ServiceInfo> CreateAsync(ServiceCreateOptions options, CancellationToken cancellationToken = default)
    {
        return CreateCoreAsync(options, cancellationToken);
    }

    private async Task<ServiceInfo> CreateCoreAsync(ServiceCreateOptions options, CancellationToken cancellationToken)
    {
        ValidateName(options.Name);
        if (string.IsNullOrWhiteSpace(options.BinaryPath))
        {
            throw new ServiceManagerException("必须通过 --binary 指定服务可执行文件路径。");
        }

        await Task.Run(() => CreateCore(options), cancellationToken).ConfigureAwait(false);

        ServiceInfo? created = await GetAsync(options.Name, cancellationToken).ConfigureAwait(false);
        return created ?? throw new ServiceManagerException($"服务 '{options.Name}' 创建后无法查询，请检查事件日志。");
    }

    private static void CreateCore(ServiceCreateOptions options)
    {
        using SafeSC_HANDLE scm = OpenScm(ScManagerAccessTypes.SC_MANAGER_ALL_ACCESS);

        using (SafeSC_HANDLE existing = AdvApi32.OpenService(scm, options.Name, ServiceAccessTypes.SERVICE_QUERY_STATUS))
        {
            if (!existing.IsInvalid)
            {
                throw new ServiceManagerException($"服务 '{options.Name}' 已存在。");
            }
        }

        string binaryPath = BuildBinaryPath(options);
        string displayName = string.IsNullOrWhiteSpace(options.DisplayName) ? options.Name : options.DisplayName!;
        bool isSystemAccount = IsSystemAccount(options.Account);

        using SafeSC_HANDLE service = AdvApi32.CreateService(
            scm,
            options.Name,
            displayName,
            (uint)ServiceAccessTypes.SERVICE_ALL_ACCESS,
            ServiceTypes.SERVICE_WIN32_OWN_PROCESS,
            MapStartType(options.StartMode),
            ServiceErrorControlType.SERVICE_ERROR_NORMAL,
            binaryPath,
            null,
            IntPtr.Zero,
            options.Dependencies.Count == 0 ? null! : options.Dependencies.ToArray(),
            string.IsNullOrWhiteSpace(options.Account) ? null! : options.Account!,
            isSystemAccount ? null! : options.Password!);

        if (service.IsInvalid)
        {
            throw Win32("无法创建服务");
        }

        if (!string.IsNullOrWhiteSpace(options.Description))
        {
            var description = new SERVICE_DESCRIPTION { lpDescription = options.Description };
            if (!AdvApi32.ChangeServiceConfig2(service, ServiceConfigOption.SERVICE_CONFIG_DESCRIPTION, in description))
            {
                throw Win32("服务已创建，但设置描述失败");
            }
        }

        if (options.StartMode == ServiceStartMode.AutomaticDelayed)
        {
            var delayed = new SERVICE_DELAYED_AUTO_START_INFO { fDelayedAutostart = true };
            if (!AdvApi32.ChangeServiceConfig2(
                    service,
                    ServiceConfigOption.SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                    in delayed))
            {
                throw Win32("服务已创建，但设置延迟自动启动失败");
            }
        }

        if (options.GrantLogonRight && !isSystemAccount && !string.IsNullOrWhiteSpace(options.Account))
        {
            WindowsAccountHelper.GrantLogonAsServiceRight(options.Account!);
        }
    }

    public Task DeleteAsync(string name, bool force = false, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => DeleteCore(name, force), cancellationToken);
    }

    private static void DeleteCore(string name, bool force)
    {
        using SafeSC_HANDLE scm = OpenScm(ScManagerAccessTypes.SC_MANAGER_ALL_ACCESS);
        using SafeSC_HANDLE service = OpenService(scm, name, ServiceAccessTypes.SERVICE_ALL_ACCESS)
            ?? throw new ServiceManagerException($"服务 '{name}' 不存在。");

        SERVICE_STATUS_PROCESS status = QueryStatus(service);
        if (status.dwCurrentState != ServiceState.SERVICE_STOPPED)
        {
            if (AdvApi32.ControlService(service, ServiceControl.SERVICE_CONTROL_STOP, out _))
            {
                if (!WaitForState(service, ServiceState.SERVICE_STOPPED, TimeSpan.FromSeconds(30)))
                {
                    if (!force)
                    {
                        throw new ServiceManagerException($"服务 '{name}' 无法在 30 秒内停止，可使用 --force 强制删除。");
                    }
                }
            }
            else if (!force)
            {
                throw Win32($"无法停止服务 '{name}'");
            }
        }

        if (!AdvApi32.DeleteService(service))
        {
            throw Win32($"无法删除服务 '{name}'");
        }
    }

    public Task StartAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using SafeSC_HANDLE scm = OpenScm(ScManagerAccessTypes.SC_MANAGER_CONNECT);
            using SafeSC_HANDLE service = OpenService(scm, name, QueryAndControl)
                ?? throw new ServiceManagerException($"服务 '{name}' 不存在。");

            SERVICE_STATUS_PROCESS status = QueryStatus(service);
            if (status.dwCurrentState == ServiceState.SERVICE_RUNNING)
            {
                return;
            }

            if (!AdvApi32.StartService(service, 0, null!))
            {
                int error = Marshal.GetLastWin32Error();
                if (error != ErrorServiceAlreadyRunning)
                {
                    throw ServiceError(error, $"无法启动服务 '{name}'");
                }
            }

            if (!WaitForState(service, ServiceState.SERVICE_RUNNING, timeout))
            {
                throw new ServiceManagerException(
                    $"服务 '{name}' 未能进入运行状态（启动失败或立即退出，请使用 'servicectl status {name}' 或事件查看器排查）。");
            }
        }, cancellationToken);
    }

    public Task StopAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using SafeSC_HANDLE scm = OpenScm(ScManagerAccessTypes.SC_MANAGER_CONNECT);
            using SafeSC_HANDLE service = OpenService(scm, name, QueryAndControl)
                ?? throw new ServiceManagerException($"服务 '{name}' 不存在。");

            SERVICE_STATUS_PROCESS status = QueryStatus(service);
            if (status.dwCurrentState == ServiceState.SERVICE_STOPPED)
            {
                return;
            }

            if (!AdvApi32.ControlService(service, ServiceControl.SERVICE_CONTROL_STOP, out _))
            {
                int error = Marshal.GetLastWin32Error();
                if (error != ErrorServiceNotActive)
                {
                    throw ServiceError(error, $"无法停止服务 '{name}'");
                }
            }

            if (!WaitForState(service, ServiceState.SERVICE_STOPPED, timeout))
            {
                throw new ServiceManagerException($"服务 '{name}' 未能在 {timeout.TotalSeconds:0} 秒内停止。");
            }
        }, cancellationToken);
    }

    public async Task RestartAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await StopAsync(name, timeout, cancellationToken).ConfigureAwait(false);
        await StartAsync(name, timeout, cancellationToken).ConfigureAwait(false);
    }

    public Task SetEnabledAsync(string name, bool enabled, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using SafeSC_HANDLE scm = OpenScm(ScManagerAccessTypes.SC_MANAGER_CONNECT);
            using SafeSC_HANDLE service = OpenService(scm, name, QueryAndChange)
                ?? throw new ServiceManagerException($"服务 '{name}' 不存在。");

            if (!AdvApi32.ChangeServiceConfig(
                    service,
                    ServiceTypes.SERVICE_NO_CHANGE,
                    enabled ? ServiceStartType.SERVICE_AUTO_START : ServiceStartType.SERVICE_DEMAND_START,
                    ServiceErrorControlType.SERVICE_NO_CHANGE,
                    null!,
                    null!,
                    IntPtr.Zero,
                    null!,
                    null!,
                    null!,
                    null!))
            {
                throw Win32($"无法修改服务 '{name}' 的启动类型");
            }
        }, cancellationToken);
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        // The Windows SCM has no equivalent of systemd's daemon-reload; configurations are read per service.
        return Task.CompletedTask;
    }

    private static ServiceInfo? GetCore(string name)
    {
        using SafeSC_HANDLE scm = OpenScm(
            ScManagerAccessTypes.SC_MANAGER_CONNECT | ScManagerAccessTypes.SC_MANAGER_ENUMERATE_SERVICE);

        using SafeSC_HANDLE? service = OpenService(scm, name, QueryOnly);
        if (service is null)
        {
            return null;
        }

        SERVICE_STATUS_PROCESS status = QueryStatus(service);
        QUERY_SERVICE_CONFIG? config = QueryConfig(service);
        string? description = QueryDescription(service);

        ServiceStartMode startMode = MapStartType(config?.dwStartType ?? ServiceStartType.SERVICE_NO_CHANGE);
        if (startMode == ServiceStartMode.Automatic && IsDelayedAutoStart(service))
        {
            startMode = ServiceStartMode.AutomaticDelayed;
        }

        return new ServiceInfo
        {
            Name = name,
            DisplayName = config?.lpDisplayName,
            Description = description,
            State = MapState(status.dwCurrentState),
            StartMode = startMode,
            ProcessId = status.dwProcessId == 0 ? null : (int)status.dwProcessId,
            BinaryPath = config?.lpBinaryPathName,
            AccountName = config?.lpServiceStartName,
            FilePath = config?.lpBinaryPathName,
            Enabled = startMode is ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayed,
        };
    }

    private static ServiceStartMode QueryStartMode(SafeSC_HANDLE scm, string name)
    {
        using SafeSC_HANDLE service = AdvApi32.OpenService(scm, name, ServiceAccessTypes.SERVICE_QUERY_CONFIG);
        if (service.IsInvalid)
        {
            return ServiceStartMode.Unknown;
        }

        QUERY_SERVICE_CONFIG? config = QueryConfig(service);
        return config is null ? ServiceStartMode.Unknown : MapStartType(config.Value.dwStartType);
    }

    private static SafeSC_HANDLE OpenScm(ScManagerAccessTypes access)
    {
        SafeSC_HANDLE handle = AdvApi32.OpenSCManager(null!, null!, access);
        if (handle.IsInvalid)
        {
            throw ServiceError(Marshal.GetLastWin32Error(), "无法打开服务控制管理器");
        }

        return handle;
    }

    private static SafeSC_HANDLE? OpenService(SafeSC_HANDLE scm, string name, ServiceAccessTypes access)
    {
        SafeSC_HANDLE handle = AdvApi32.OpenService(scm, name, access);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorServiceDoesNotExist)
            {
                handle.Dispose();
                return null;
            }

            throw ServiceError(error, $"无法打开服务 '{name}'");
        }

        return handle;
    }

    private static SERVICE_STATUS_PROCESS QueryStatus(SafeSC_HANDLE service)
    {
        SERVICE_STATUS_PROCESS status = AdvApi32.QueryServiceStatusEx<SERVICE_STATUS_PROCESS>(
            service,
            SC_STATUS_TYPE.SC_STATUS_PROCESS_INFO);

        if (status.dwCurrentState == 0)
        {
            throw Win32("无法查询服务状态");
        }

        return status;
    }

    private static QUERY_SERVICE_CONFIG? QueryConfig(SafeSC_HANDLE service)
    {
        _ = AdvApi32.QueryServiceConfig(service, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            return AdvApi32.QueryServiceConfig(service, buffer, needed, out _)
                ? Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(buffer)
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? QueryDescription(SafeSC_HANDLE service)
    {
        try
        {
            return AdvApi32.QueryServiceConfig2(
                service,
                ServiceConfigOption.SERVICE_CONFIG_DESCRIPTION,
                out SERVICE_DESCRIPTION description)
                ? description.lpDescription
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsDelayedAutoStart(SafeSC_HANDLE service)
    {
        try
        {
            return AdvApi32.QueryServiceConfig2(
                service,
                ServiceConfigOption.SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
                out SERVICE_DELAYED_AUTO_START_INFO info) && info.fDelayedAutostart;
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitForState(SafeSC_HANDLE service, ServiceState desired, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ServiceState state = QueryStatus(service).dwCurrentState;
            if (state == desired)
            {
                return true;
            }

            if (desired == ServiceState.SERVICE_RUNNING && state == ServiceState.SERVICE_STOPPED)
            {
                return false;
            }

            Thread.Sleep(250);
        }

        return QueryStatus(service).dwCurrentState == desired;
    }

    private static string BuildBinaryPath(ServiceCreateOptions options)
    {
        string binary = options.BinaryPath.Trim();
        if (binary.Contains(' ') && !binary.StartsWith('"'))
        {
            binary = $"\"{binary}\"";
        }

        return string.IsNullOrWhiteSpace(options.Arguments) ? binary : $"{binary} {options.Arguments!.Trim()}";
    }

    private static bool IsSystemAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account))
        {
            return true;
        }

        return account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
            || account.Equals("NT AUTHORITY\\LocalService", StringComparison.OrdinalIgnoreCase)
            || account.Equals("NT AUTHORITY\\NetworkService", StringComparison.OrdinalIgnoreCase)
            || account.Equals("LocalService", StringComparison.OrdinalIgnoreCase)
            || account.Equals("NetworkService", StringComparison.OrdinalIgnoreCase);
    }

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ServiceManagerException("服务名不能为空。");
        }

        if (name.Length > 256 || name.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new ServiceManagerException($"服务名 '{name}' 无效：长度需小于 256 且不能包含 '/' 或 '\\'。");
        }
    }

    private static ServiceRunState MapState(ServiceState state) => state switch
    {
        ServiceState.SERVICE_STOPPED => ServiceRunState.Stopped,
        ServiceState.SERVICE_START_PENDING => ServiceRunState.StartPending,
        ServiceState.SERVICE_STOP_PENDING => ServiceRunState.StopPending,
        ServiceState.SERVICE_RUNNING => ServiceRunState.Running,
        ServiceState.SERVICE_CONTINUE_PENDING => ServiceRunState.ContinuePending,
        ServiceState.SERVICE_PAUSE_PENDING => ServiceRunState.PausePending,
        ServiceState.SERVICE_PAUSED => ServiceRunState.Paused,
        _ => ServiceRunState.Unknown,
    };

    private static ServiceStartMode MapStartType(ServiceStartType startType) => startType switch
    {
        ServiceStartType.SERVICE_BOOT_START => ServiceStartMode.Boot,
        ServiceStartType.SERVICE_SYSTEM_START => ServiceStartMode.System,
        ServiceStartType.SERVICE_AUTO_START => ServiceStartMode.Automatic,
        ServiceStartType.SERVICE_DEMAND_START => ServiceStartMode.Manual,
        ServiceStartType.SERVICE_DISABLED => ServiceStartMode.Disabled,
        _ => ServiceStartMode.Unknown,
    };

    private static ServiceStartType MapStartType(ServiceStartMode startMode) => startMode switch
    {
        ServiceStartMode.Boot => ServiceStartType.SERVICE_BOOT_START,
        ServiceStartMode.System => ServiceStartType.SERVICE_SYSTEM_START,
        ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayed => ServiceStartType.SERVICE_AUTO_START,
        ServiceStartMode.Manual => ServiceStartType.SERVICE_DEMAND_START,
        ServiceStartMode.Disabled => ServiceStartType.SERVICE_DISABLED,
        _ => ServiceStartType.SERVICE_DEMAND_START,
    };

    private static Win32Exception Win32(string action) => ServiceError(Marshal.GetLastWin32Error(), action);

    private static Win32Exception ServiceError(int error, string action)
    {
        string hint = error switch
        {
            5 => "（需要管理员权限，请以管理员身份运行此命令）",
            ErrorServiceDoesNotExist => string.Empty,
            _ => string.Empty,
        };

        return new Win32Exception(error, $"{action}：{new Win32Exception(error).Message}{hint}");
    }
}
