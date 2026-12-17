namespace ServiceBootDaemon.Options
{
    /// <summary>
    /// Zenoh 配置查询服务配置。
    /// </summary>
    public sealed class ZenohOptions
    {
        public const string SectionName = "Zenoh";

        /// <summary>
        /// 配置查询的 key expression，默认 service/boot/config。
        /// </summary>
        public string KeyExpression { get; set; } = "service/boot/config";

        /// <summary>
        /// 可选的 Zenoh JSON 配置；为空时使用 Zenoh 默认配置。
        /// </summary>
        public string? ConfigJson { get; set; }
    }
}
