namespace ServiceBootDaemon.Options
{
    /// <summary>
    /// 服务运行状态巡检配置。
    /// </summary>
    public sealed class ServiceMonitorOptions
    {
        public const string SectionName = "ServiceMonitor";

        /// <summary>
        /// 巡检间隔（秒），默认 15 秒。
        /// </summary>
        public int CheckIntervalSeconds { get; set; } = 15;
    }
}
