using System.Runtime.Versioning;
using Tmds.DBus.Protocol;

namespace ServiceManagement.Linux;

/// <summary>Snapshot of one systemd unit taken from org.freedesktop.systemd1.</summary>
internal sealed record UnitStatus(
    string Name,
    string ObjectPath,
    string LoadState,
    string ActiveState,
    string SubState,
    string Result,
    string Description,
    string FragmentPath,
    uint MainPid);

/// <summary>A unit returned by ListUnits().</summary>
internal sealed record UnitEntry(
    string Name,
    string Description,
    string LoadState,
    string ActiveState,
    string SubState,
    string ObjectPath);

/// <summary>A change reported by EnableUnitFiles/DisableUnitFiles.</summary>
internal sealed record UnitFileChange(string Type, string File, string Destination);

/// <summary>
/// Thin D-Bus client for the systemd Manager/Unit interfaces built on Tmds.DBus.Protocol.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class SystemdClient : IDisposable
{
    private const string Destination = "org.freedesktop.systemd1";
    private const string ManagerPath = "/org/freedesktop/systemd1";
    private const string ManagerInterface = "org.freedesktop.systemd1.Manager";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string UnitInterface = "org.freedesktop.systemd1.Unit";

    private static readonly MessageValueReader<List<UnitEntry>> s_listUnitsReader = static (message, _) =>
    {
        Reader reader = message.GetBodyReader();
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        var units = new List<UnitEntry>();
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            string name = reader.ReadString();
            string description = reader.ReadString();
            string loadState = reader.ReadString();
            string activeState = reader.ReadString();
            string subState = reader.ReadString();
            _ = reader.ReadString();             // following
            string objectPath = reader.ReadObjectPathAsString();
            _ = reader.ReadUInt32();             // job id
            _ = reader.ReadString();             // job type
            _ = reader.ReadObjectPathAsString(); // job path
            units.Add(new UnitEntry(name, description, loadState, activeState, subState, objectPath));
        }

        return units;
    };

    private static readonly MessageValueReader<Dictionary<string, VariantValue>> s_getAllReader = static (message, _) =>
        message.GetBodyReader().ReadDictionaryOfStringToVariantValue();

    private static readonly MessageValueReader<List<UnitFileChange>> s_unitFileChangesWithFlagReader = static (message, _) =>
    {
        Reader reader = message.GetBodyReader();
        _ = reader.ReadBool(); // carry_install
        return ReadUnitFileChanges(ref reader);
    };

    private static readonly MessageValueReader<List<UnitFileChange>> s_unitFileChangesReader = static (message, _) =>
    {
        Reader reader = message.GetBodyReader();
        return ReadUnitFileChanges(ref reader);
    };

    private static readonly MessageValueReader<List<KeyValuePair<string, string>>> s_unitFilesReader = static (message, _) =>
    {
        Reader reader = message.GetBodyReader();
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        var files = new List<KeyValuePair<string, string>>();
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            string path = reader.ReadString();
            string state = reader.ReadString();
            files.Add(new KeyValuePair<string, string>(path, state));
        }

        return files;
    };

    private static readonly MessageValueReader<string> s_objectPathReader = static (message, _) =>
        message.GetBodyReader().ReadObjectPathAsString();

    private readonly DBusConnection _connection;

    private SystemdClient(DBusConnection connection, bool userScope)
    {
        _connection = connection;
        UserScope = userScope;
    }

    public bool UserScope { get; }

    public static async Task<SystemdClient> ConnectAsync(bool userScope, CancellationToken cancellationToken = default)
    {
        string? address = userScope ? DBusAddress.Session : DBusAddress.System;
        if (string.IsNullOrEmpty(address))
        {
            throw new ServiceManagerException("未找到可用的 D-Bus 地址，无法连接 systemd。");
        }

        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ServiceManagerException)
        {
            connection.Dispose();
            throw new ServiceManagerException(
                $"无法连接 {(userScope ? "会话" : "系统")} D-Bus（{address}）：{ex.Message}",
                ex);
        }

        return new SystemdClient(connection, userScope);
    }

    public async Task<IReadOnlyList<UnitEntry>> ListUnitsAsync(CancellationToken cancellationToken = default)
    {
        MessageBuffer request = BuildListUnitsRequest();
        List<UnitEntry> units = await _connection
            .CallMethodAsync(request, s_listUnitsReader, null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        return units;
    }

    public async Task<IReadOnlyDictionary<string, string>> ListUnitFilesAsync(CancellationToken cancellationToken = default)
    {
        MessageBuffer request = BuildListUnitFilesRequest();
        List<KeyValuePair<string, string>> files = await _connection
            .CallMethodAsync(request, s_unitFilesReader, null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> file in files)
        {
            map[file.Key] = file.Value;
        }

        return map;
    }

    public async Task<UnitStatus?> GetUnitStatusAsync(string name, CancellationToken cancellationToken = default)
    {
        string? objectPath = await TryLoadUnitAsync(name, cancellationToken).ConfigureAwait(false);
        if (objectPath is null)
        {
            return null;
        }

        Dictionary<string, VariantValue> properties = await GetPropertiesAsync(
                objectPath,
                UnitInterface,
                cancellationToken)
            .ConfigureAwait(false);

        return new UnitStatus(
            name,
            objectPath,
            GetString(properties, "LoadState"),
            GetString(properties, "ActiveState"),
            GetString(properties, "SubState"),
            GetString(properties, "Result"),
            GetString(properties, "Description"),
            GetString(properties, "FragmentPath"),
            GetUInt32(properties, "MainPID"));
    }

    public async Task<string?> TryGetUnitFileStateAsync(string name, CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, string> files = await ListUnitFilesAsync(cancellationToken).ConfigureAwait(false);
        foreach (KeyValuePair<string, string> file in files)
        {
            if (file.Key.EndsWith("/" + name, StringComparison.Ordinal))
            {
                return file.Value;
            }
        }

        return null;
    }

    public async Task StartUnitAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        UnitStatus? status = await GetUnitStatusAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceManagerException($"单元 '{name}' 不存在。");

        if (status.ActiveState == "active")
        {
            return;
        }

        if (status.ActiveState == "failed")
        {
            await ResetFailedAsync(name, cancellationToken).ConfigureAwait(false);
        }

        await CallUnitMethodAsync(name, "StartUnit", cancellationToken).ConfigureAwait(false);
        await WaitForStateAsync(name, targetActive: true, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopUnitAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        UnitStatus? status = await GetUnitStatusAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceManagerException($"单元 '{name}' 不存在。");

        if (status.ActiveState is "inactive" or "failed")
        {
            return;
        }

        await CallUnitMethodAsync(name, "StopUnit", cancellationToken).ConfigureAwait(false);
        await WaitForStateAsync(name, targetActive: false, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task RestartUnitAsync(string name, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        _ = await GetUnitStatusAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceManagerException($"单元 '{name}' 不存在。");

        await CallUnitMethodAsync(name, "RestartUnit", cancellationToken).ConfigureAwait(false);
        await WaitForStateAsync(name, targetActive: true, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UnitFileChange>> EnableAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        MessageBuffer request = BuildEnableRequest(name);
        List<UnitFileChange> changes = await _connection
            .CallMethodAsync(request, s_unitFileChangesWithFlagReader, null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        return changes;
    }

    public async Task<IReadOnlyList<UnitFileChange>> DisableAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        MessageBuffer request = BuildDisableRequest(name);
        List<UnitFileChange> changes = await _connection
            .CallMethodAsync(request, s_unitFileChangesReader, null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        return changes;
    }

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        MessageBuffer request = BuildReloadRequest();
        await _connection.CallMethodAsync(request).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _connection.Dispose();

    private MessageBuffer BuildListUnitsRequest()
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            "ListUnits",
            string.Empty,
            MessageFlags.None);
        return writer.CreateMessage();
    }

    private MessageBuffer BuildListUnitFilesRequest()
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            "ListUnitFiles",
            string.Empty,
            MessageFlags.None);
        return writer.CreateMessage();
    }

    private MessageBuffer BuildReloadRequest()
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            "Reload",
            string.Empty,
            MessageFlags.None);
        return writer.CreateMessage();
    }

    private MessageBuffer BuildLoadUnitRequest(string name)
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            "LoadUnit",
            "s",
            MessageFlags.None);
        writer.WriteString(name);
        return writer.CreateMessage();
    }

    private MessageBuffer BuildUnitMethodRequest(string name, string member)
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            member,
            "ss",
            MessageFlags.None);
        writer.WriteString(name);
        writer.WriteString("replace");
        return writer.CreateMessage();
    }

    private MessageBuffer BuildResetFailedRequest(string name)
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            "ResetFailedUnit",
            "s",
            MessageFlags.None);
        writer.WriteString(name);
        return writer.CreateMessage();
    }

    private MessageBuffer BuildEnableRequest(string name)
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            "EnableUnitFiles",
            "asbb",
            MessageFlags.None);
        writer.WriteArray(new[] { name });
        writer.WriteBool(false); // runtime
        writer.WriteBool(true);  // force
        return writer.CreateMessage();
    }

    private MessageBuffer BuildDisableRequest(string name)
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            ManagerPath,
            ManagerInterface,
            "DisableUnitFiles",
            "asb",
            MessageFlags.None);
        writer.WriteArray(new[] { name });
        writer.WriteBool(false); // runtime
        return writer.CreateMessage();
    }

    private MessageBuffer BuildGetAllRequest(string objectPath, string @interface)
    {
        using MessageWriter writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            Destination,
            objectPath,
            PropertiesInterface,
            "GetAll",
            "s",
            MessageFlags.None);
        writer.WriteString(@interface);
        return writer.CreateMessage();
    }

    private async Task<string?> TryLoadUnitAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            return await LoadUnitAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException ex) when (ex.ErrorName.EndsWith(".NoSuchUnit", StringComparison.Ordinal))
        {
            return null;
        }
    }

    private async Task<string> LoadUnitAsync(string name, CancellationToken cancellationToken)
    {
        MessageBuffer request = BuildLoadUnitRequest(name);
        return await _connection
            .CallMethodAsync(request, s_objectPathReader, null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task CallUnitMethodAsync(string name, string member, CancellationToken cancellationToken)
    {
        MessageBuffer request = BuildUnitMethodRequest(name, member);
        _ = await _connection
            .CallMethodAsync(request, s_objectPathReader, null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ResetFailedAsync(string name, CancellationToken cancellationToken)
    {
        MessageBuffer request = BuildResetFailedRequest(name);
        await _connection.CallMethodAsync(request).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, VariantValue>> GetPropertiesAsync(
        string objectPath,
        string @interface,
        CancellationToken cancellationToken)
    {
        MessageBuffer request = BuildGetAllRequest(objectPath, @interface);
        return await _connection
            .CallMethodAsync(request, s_getAllReader, null)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task WaitForStateAsync(
        string name,
        bool targetActive,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            UnitStatus? status = await GetUnitStatusAsync(name, cancellationToken).ConfigureAwait(false)
                ?? throw new ServiceManagerException($"单元 '{name}' 在等待状态变更时被移除。");

            if (targetActive)
            {
                if (status.ActiveState == "active")
                {
                    return;
                }

                if (status.ActiveState == "failed")
                {
                    throw new ServiceManagerException(
                        $"单元 '{name}' 启动失败（sub-state: {status.SubState}, result: {status.Result}）。");
                }

                if (status.ActiveState == "inactive" && status.SubState == "dead")
                {
                    if (status.Result == "success")
                    {
                        return;
                    }

                    throw new ServiceManagerException(
                        $"单元 '{name}' 启动后立即退出（result: {status.Result}）。");
                }
            }
            else if (status.ActiveState is "inactive" or "failed")
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new ServiceManagerException(
                    $"单元 '{name}' 未能在 {timeout.TotalSeconds:0} 秒内{(targetActive ? "启动" : "停止")}。");
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private static List<UnitFileChange> ReadUnitFileChanges(ref Reader reader)
    {
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        var changes = new List<UnitFileChange>();
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            string type = reader.ReadString();
            string file = reader.ReadString();
            string destination = reader.ReadString();
            changes.Add(new UnitFileChange(type, file, destination));
        }

        return changes;
    }

    private static string GetString(Dictionary<string, VariantValue> properties, string name)
    {
        return properties.TryGetValue(name, out VariantValue value) && value.Type == VariantValueType.String
            ? value.GetString()
            : string.Empty;
    }

    private static uint GetUInt32(Dictionary<string, VariantValue> properties, string name)
    {
        return properties.TryGetValue(name, out VariantValue value) && value.Type == VariantValueType.UInt32
            ? value.GetUInt32()
            : 0u;
    }
}
