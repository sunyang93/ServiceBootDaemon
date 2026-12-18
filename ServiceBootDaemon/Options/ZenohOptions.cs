namespace ServiceBootDaemon.Options
{
    /// <summary>
    /// Zenoh 配置查询服务配置。
    /// </summary>
    public sealed class ZenohOptions
    {
        public const string SectionName = "Zenoh";

        /// <summary>
        /// 配置查询的 key expression，默认 service/boot/appsetting。
        /// </summary>
        public string AppSettingKeyExpression { get; set; } = "service/boot/appsetting";

        /// <summary>
        /// 进程信息查询的 key expression，默认 service/boot/process。
        /// </summary>
        public string ProcessInfoKeyExpression { get; set; } = "service/boot/process";

        /// <summary>
        /// LivelinessToken 使用的 key expression，默认 service/boot/alive。
        /// </summary>
        public string LivelinessKeyExpression { get; set; } = "service/boot/alive";

        /// <summary>
        /// 可选的 Zenoh JSON 配置；为空时使用 Zenoh 默认配置。
        /// </summary>
        public string? ConfigJson { get; set; }
    }
}
