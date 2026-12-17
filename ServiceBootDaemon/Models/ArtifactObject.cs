using Semver;

namespace ServiceBootDaemon.Models
{
    /// <summary>符合“{前缀}/{版本}.{压缩模式}”命名规则的对象。</summary>
    public sealed record ArtifactObject(
        string Key,
        string VersionText,
        SemVersion Version,
        string Compression,
        long Size,
        DateTime? LastModified);
}
