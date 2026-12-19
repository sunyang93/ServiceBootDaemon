namespace ServiceBootDaemon.Options
{
    /// <summary>
    /// 包检查与部署 Worker 配置。
    /// </summary>
    public sealed class PackageMonitorOptions
    {
        public const string SectionName = "PackageMonitor";

        /// <summary>
        /// 是否启用 PackageMonitorWorker，默认启用。
        /// 禁用后不会查询 S3、下载或部署新版本，但服务巡检和 Zenoh 查询仍会运行。
        /// </summary>
        public bool Enabled { get; set; } = true;
    }
}
