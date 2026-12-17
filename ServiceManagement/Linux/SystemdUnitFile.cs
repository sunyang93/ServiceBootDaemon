using System.Text;

namespace ServiceManagement.Linux;

/// <summary>
/// Reads and writes systemd `.service` unit files.
/// </summary>
internal static class SystemdUnitFile
{
    public const string ServiceSuffix = ".service";

    private static readonly string[] KnownUnitSuffixes =
    [
        ".service", ".socket", ".device", ".mount", ".automount", ".swap",
        ".target", ".path", ".timer", ".slice", ".scope",
    ];

    public static string NormalizeServiceName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ServiceManagerException("服务名不能为空。");
        }

        string trimmed = name.Trim();
        if (trimmed.IndexOfAny(['/', '\\', '\n', '\r', '\0']) >= 0 || trimmed.Any(char.IsWhiteSpace))
        {
            throw new ServiceManagerException($"服务名 '{name}' 无效：不能包含路径分隔符或空白字符。");
        }

        bool hasUnitSuffix = KnownUnitSuffixes.Any(suffix =>
            trimmed.EndsWith(suffix, StringComparison.Ordinal));
        return hasUnitSuffix ? trimmed : trimmed + ServiceSuffix;
    }

    public static string Build(ServiceCreateOptions options, bool userScope)
    {
        string description = string.IsNullOrWhiteSpace(options.Description)
            ? (string.IsNullOrWhiteSpace(options.DisplayName) ? options.Name : options.DisplayName!)
            : options.Description!;

        var builder = new StringBuilder();
        builder.AppendLine("[Unit]");
        builder.AppendLine($"Description={Sanitize(description)}");

        var after = new List<string> { "network.target" };
        after.AddRange(options.Dependencies.Where(d => !string.IsNullOrWhiteSpace(d)).Select(NormalizeServiceName));
        builder.AppendLine($"After={string.Join(' ', after)}");

        if (options.Dependencies.Count > 0)
        {
            IEnumerable<string> requires = options.Dependencies
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(NormalizeServiceName);
            builder.AppendLine($"Requires={string.Join(' ', requires)}");
        }

        builder.AppendLine();
        builder.AppendLine("[Service]");
        builder.AppendLine("Type=simple");

        string execStart = QuoteExecutable(options.BinaryPath);
        if (!string.IsNullOrWhiteSpace(options.Arguments))
        {
            execStart += " " + options.Arguments!.Trim();
        }

        builder.AppendLine($"ExecStart={execStart}");

        if (!string.IsNullOrWhiteSpace(options.WorkingDirectory))
        {
            builder.AppendLine($"WorkingDirectory={Sanitize(options.WorkingDirectory!)}");
        }

        if (!string.IsNullOrWhiteSpace(options.Account))
        {
            builder.AppendLine($"User={Sanitize(options.Account!)}");
        }

        foreach (KeyValuePair<string, string> variable in options.Environment)
        {
            builder.AppendLine($"Environment=\"{Sanitize(variable.Key)}={Sanitize(variable.Value)}\"");
        }

        builder.AppendLine("Restart=on-failure");
        builder.AppendLine("RestartSec=5");
        builder.AppendLine();

        builder.AppendLine("[Install]");
        builder.AppendLine(userScope ? "WantedBy=default.target" : "WantedBy=multi-user.target");

        return builder.ToString();
    }

    /// <summary>
    /// Best-effort extraction of ExecStart/User from a unit file for display purposes.
    /// </summary>
    public static (string? ExecStart, string? User) ReadServiceSection(string? unitFilePath)
    {
        if (string.IsNullOrWhiteSpace(unitFilePath) || !File.Exists(unitFilePath))
        {
            return (null, null);
        }

        try
        {
            string? execStart = null;
            string? user = null;
            bool inServiceSection = false;

            foreach (string rawLine in File.ReadLines(unitFilePath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                {
                    continue;
                }

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inServiceSection = line.Equals("[Service]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inServiceSection)
                {
                    continue;
                }

                int separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                string key = line[..separator].Trim();
                string value = line[(separator + 1)..].Trim();
                if (key.Equals("ExecStart", StringComparison.OrdinalIgnoreCase))
                {
                    execStart = value;
                }
                else if (key.Equals("User", StringComparison.OrdinalIgnoreCase))
                {
                    user = value;
                }
            }

            return (execStart, user);
        }
        catch (IOException)
        {
            return (null, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private static string QuoteExecutable(string path)
    {
        string value = Sanitize(path.Trim());
        return value.Contains(' ') || value.Contains('\t') ? $"\"{value.Replace("\"", "\\\"")}\"" : value;
    }

    private static string Sanitize(string value) =>
        value.Replace("\r", " ").Replace("\n", " ").Replace("%", "%%");
}
