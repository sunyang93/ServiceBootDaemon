namespace ServiceManagement;

/// <summary>
/// Platform independent abstraction over the Windows Service Control Manager and Linux systemd.
/// </summary>
public interface IServiceManager
{
    /// <summary>Human readable platform description shown by the CLI.</summary>
    string Platform { get; }

    /// <summary>True when the platform tracks an explicit "enabled at boot" flag.</summary>
    bool SupportsEnabledState { get; }

    Task<IReadOnlyList<ServiceInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns null when the service does not exist.</summary>
    Task<ServiceInfo?> GetAsync(string name, CancellationToken cancellationToken = default);

    Task<ServiceInfo> CreateAsync(ServiceCreateOptions options, CancellationToken cancellationToken = default);

    Task DeleteAsync(string name, bool force = false, CancellationToken cancellationToken = default);

    Task StartAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default);

    Task StopAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default);

    Task RestartAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Enables or disables start at boot.</summary>
    Task SetEnabledAsync(string name, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Re-reads service definitions (systemd daemon-reload, no-op on Windows).</summary>
    Task ReloadAsync(CancellationToken cancellationToken = default);
}
