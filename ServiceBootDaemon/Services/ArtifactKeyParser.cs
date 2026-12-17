using Semver;
using ServiceBootDaemon.Models;

namespace ServiceBootDaemon.Services
{
    public static class ArtifactKeyParser
    {
        public static readonly string[] SupportedCompressions = ["zip", "7z"];

        /// <summary>
        /// 解析对象键 {prefix}/{version}.{compression}。
        /// version 必须满足 SemVer 2.0.0 严格格式，compression 仅支持 zip 和 7z。
        /// </summary>
        public static bool TryParse(
            string key,
            string prefix,
            out ArtifactObject? artifact)
        {
            artifact = null;

            var normalizedPrefix = NormalizePrefix(prefix);
            var keyPrefix = normalizedPrefix + "/";

            if (!key.StartsWith(keyPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            var fileName = key[keyPrefix.Length..];
            if (fileName.Length == 0 || fileName.Contains('/'))
            {
                return false;
            }

            string? compression = null;
            string? versionText = null;

            foreach (var candidate in SupportedCompressions)
            {
                var suffix = "." + candidate;
                if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    compression = candidate;
                    versionText = fileName[..^suffix.Length];
                    break;
                }
            }

            if (compression is null || string.IsNullOrEmpty(versionText))
            {
                return false;
            }

            if (!SemVersion.TryParse(versionText, SemVersionStyles.Strict, out var version) || version is null)
            {
                return false;
            }

            artifact = new ArtifactObject(
                key,
                versionText,
                version,
                compression,
                0,
                null);

            return true;
        }

        public static string NormalizePrefix(string prefix)
        {
            return prefix.Trim().Trim('/');
        }
    }
}
