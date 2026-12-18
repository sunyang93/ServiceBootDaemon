namespace ServiceBootDaemon.Options
{
    public sealed class S3Options
    {
        public const string SectionName = "S3";

        /// <summary>S3 兼容服务地址（RustFS、MinIO 等），例如 http://127.0.0.1:9000。</summary>
        public string ServiceUrl { get; set; } = string.Empty;

        public string AccessKey { get; set; } = string.Empty;

        public string SecretKey { get; set; } = string.Empty;

        /// <summary>签名使用的区域，S3 兼容服务一般使用 us-east-1。</summary>
        public string Region { get; set; } = "us-east-1";

        public string Bucket { get; set; } = string.Empty;

        /// <summary>对象键前缀，例如 releases，对象键格式为 {Prefix}/{Version}.{zip|7z}。</summary>
        public string Prefix { get; set; } = string.Empty;

        /// <summary>S3 兼容服务（RustFS/MinIO 等）通常需要路径风格访问。</summary>
        public bool ForcePathStyle { get; set; } = true;

        /// <summary>查询周期（秒），默认 30 秒。</summary>
        public int PollIntervalSeconds { get; set; } = 30;

        /// <summary>单次查询超时时间（秒），默认 10 秒。超时后放弃本次查询，不自动重试。</summary>
        public int QueryTimeoutSeconds { get; set; } = 10;

        /// <summary>单次下载超时时间（秒），默认 300 秒。超时后放弃本次下载，不自动重试。</summary>
        public int DownloadTimeoutSeconds { get; set; } = 300;

        /// <summary>S3 连续失败多少次后打开熔断器，默认 3 次。</summary>
        public int CircuitBreakerFailureThreshold { get; set; } = 3;

        /// <summary>熔断器打开后等待多少秒再允许半开探测，默认 60 秒。</summary>
        public int CircuitBreakerOpenSeconds { get; set; } = 60;
    }
}
