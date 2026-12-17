using System.Text.Json.Serialization;

namespace ServiceManagement;

/// <summary>
/// Current run state of a service, normalized across Windows SCM and systemd.
/// </summary>
public enum ServiceRunState
{
    Unknown,
    Stopped,
    StartPending,
    StopPending,
    Running,
    ContinuePending,
    PausePending,
    Paused,
    Failed,
}

/// <summary>
/// How a service is started, normalized across Windows SCM and systemd.
/// </summary>
public enum ServiceStartMode
{
    Unknown,
    Boot,
    System,
    Automatic,
    AutomaticDelayed,
    Manual,
    Disabled,
}

/// <summary>
/// Snapshot of a service.
/// </summary>
public sealed record ServiceInfo
{
    public required string Name { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public ServiceRunState State { get; init; } = ServiceRunState.Unknown;

    /// <summary>systemd SubState, e.g. "running", "dead", "exited".</summary>
    public string? SubState { get; init; }

    public ServiceStartMode StartMode { get; init; } = ServiceStartMode.Unknown;

    public int? ProcessId { get; init; }

    public string? BinaryPath { get; init; }

    public string? AccountName { get; init; }

    /// <summary>Whether the service is enabled at boot (systemd). Null when not applicable.</summary>
    public bool? Enabled { get; init; }

    /// <summary>systemd unit file state: enabled, disabled, static, masked, ...</summary>
    public string? UnitFileState { get; init; }

    /// <summary>Path of the backing unit file (systemd) or the image path (Windows).</summary>
    public string? FilePath { get; init; }

    [JsonIgnore]
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName!;
}

/// <summary>
/// Input for creating a service.
/// </summary>
public sealed record ServiceCreateOptions
{
    public required string Name { get; init; }

    public required string BinaryPath { get; init; }

    public string? Arguments { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public ServiceStartMode StartMode { get; init; } = ServiceStartMode.Automatic;

    /// <summary>Account to run the service as (Windows: lpServiceStartName, Linux: User=).</summary>
    public string? Account { get; init; }

    /// <summary>Account password (Windows only).</summary>
    public string? Password { get; init; }

    public string? WorkingDirectory { get; init; }

    public IReadOnlyList<string> Dependencies { get; init; } = Array.Empty<string>();

    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>Grant the "Log on as a service" right to the account (Windows only).</summary>
    public bool GrantLogonRight { get; init; }

    /// <summary>Start the service right after creation.</summary>
    public bool StartAfterCreate { get; init; }

    /// <summary>Operate on the systemd user instance instead of the system instance.</summary>
    public bool UserScope { get; init; }
}

/// <summary>
/// Error raised by a service manager implementation with a user-facing message.
/// </summary>
public sealed class ServiceManagerException : Exception
{
    public ServiceManagerException(string message)
        : base(message)
    {
    }

    public ServiceManagerException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
