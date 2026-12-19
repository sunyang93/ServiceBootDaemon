using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Serilog;
using ServiceBootDaemon.Options;
using ServiceBootDaemon.Services;

namespace ServiceBootDaemon
{
    public class Program
    {
        public static void Main(string[] args)
        {
            // Windows 服务启动时默认工作目录为 System32，
            // 切换到程序目录，确保 appsettings.json、日志及相对部署目录都基于程序目录解析。
            if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
            {
                Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            }

            var builder = Host.CreateApplicationBuilder(args);

            // Windows 服务支持：作为 Windows 服务运行时使用 WindowsServiceLifetime。
            builder.Services.AddWindowsService(options =>
            {
                options.ServiceName = "ServiceBootDaemon";
            });

            // Linux systemd 支持：在 systemd 下运行时使用 SystemdLifetime 并通过 Type=notify 上报就绪状态。
            builder.Services.AddSystemd();

            // 使用 Serilog 统一日志输出：控制台 + 按天滚动的 JSON 文件。
            // 具体 Sink、级别和保留策略均由 appsettings.json 的 Serilog 节配置。
            builder.Logging.ClearProviders();
            // 由 Serilog 统一决定日志级别，避免默认 Logging 过滤器提前截断日志。
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Services.AddSerilog((services, loggerConfiguration) => loggerConfiguration
                .ReadFrom.Configuration(builder.Configuration)
                .ReadFrom.Services(services));

            builder.Services
                .AddOptions<S3Options>()
                .Bind(builder.Configuration.GetSection(S3Options.SectionName))
                .Validate(o => !string.IsNullOrWhiteSpace(o.ServiceUrl), "S3:ServiceUrl 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.Bucket), "S3:Bucket 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.Prefix), "S3:Prefix 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.Region), "S3:Region 不能为空")
                .Validate(o => o.PollIntervalSeconds > 0, "S3:PollIntervalSeconds 必须大于 0")
                .Validate(o => o.QueryTimeoutSeconds > 0, "S3:QueryTimeoutSeconds 必须大于 0")
                .Validate(o => o.DownloadTimeoutSeconds > 0, "S3:DownloadTimeoutSeconds 必须大于 0")
                .Validate(o => o.CircuitBreakerFailureThreshold > 0, "S3:CircuitBreakerFailureThreshold 必须大于 0")
                .Validate(o => o.CircuitBreakerOpenSeconds > 0, "S3:CircuitBreakerOpenSeconds 必须大于 0")
                .Validate(
                    o => string.IsNullOrWhiteSpace(o.AccessKey) == string.IsNullOrWhiteSpace(o.SecretKey),
                    "S3:AccessKey 与 S3:SecretKey 必须同时配置")
                .ValidateOnStart();

            builder.Services
                .AddOptions<PackageOptions>()
                .Bind(builder.Configuration.GetSection(PackageOptions.SectionName))
                .Validate(o => !string.IsNullOrWhiteSpace(o.Directory), "Package:Directory 不能为空")
                .ValidateOnStart();

            builder.Services.AddSingleton<IAmazonS3>(sp =>
            {
                var options = sp.GetRequiredService<IOptions<S3Options>>().Value;
                // 注意：AWSSDK v4 中不要同时设置 RegionEndpoint 和 ServiceURL，
                // 否则 RegionEndpoint 会覆盖自定义服务地址，请求会被发往 AWS 官方 S3，
                // 从而报 “The AWS Access Key Id you provided does not exist in our records.”
                var config = new AmazonS3Config
                {
                    ServiceURL = options.ServiceUrl,
                    ForcePathStyle = options.ForcePathStyle,
                    AuthenticationRegion = options.Region,
                    RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                    ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                };

                if (!string.IsNullOrWhiteSpace(options.AccessKey))
                {
                    return new AmazonS3Client(
                        new BasicAWSCredentials(options.AccessKey, options.SecretKey),
                        config);
                }

                return new AmazonS3Client(config);
            });

            builder.Services
                .AddOptions<ServiceOptions>()
                .Bind(builder.Configuration.GetSection(ServiceOptions.SectionName))
                .Validate(o => !string.IsNullOrWhiteSpace(o.Directory), "Service:Directory 不能为空")
                .ValidateOnStart();

            builder.Services
                .AddOptions<ServiceManagementOptions>()
                .Bind(builder.Configuration.GetSection(ServiceManagementOptions.SectionName))
                .Validate(o => !string.IsNullOrWhiteSpace(o.Windows.Name), "ServiceManagement:Windows:Name 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.Windows.BinaryPath), "ServiceManagement:Windows:BinaryPath 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.Linux.Name), "ServiceManagement:Linux:Name 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.Linux.BinaryPath), "ServiceManagement:Linux:BinaryPath 不能为空")
                .ValidateOnStart();

            builder.Services
                .AddOptions<PackageMonitorOptions>()
                .Bind(builder.Configuration.GetSection(PackageMonitorOptions.SectionName))
                .ValidateOnStart();

            builder.Services
                .AddOptions<ServiceMonitorOptions>()
                .Bind(builder.Configuration.GetSection(ServiceMonitorOptions.SectionName))
                .Validate(o => o.CheckIntervalSeconds > 0, "ServiceMonitor:CheckIntervalSeconds 必须大于 0")
                .ValidateOnStart();

            builder.Services
                .AddOptions<ZenohOptions>()
                .Bind(builder.Configuration.GetSection(ZenohOptions.SectionName))
                .Validate(o => !string.IsNullOrWhiteSpace(o.AppSettingKeyExpression), "Zenoh:AppSettingKeyExpression 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.ProcessInfoKeyExpression), "Zenoh:ProcessInfoKeyExpression 不能为空")
                .Validate(o => !string.IsNullOrWhiteSpace(o.LivelinessKeyExpression), "Zenoh:LivelinessKeyExpression 不能为空")
                .ValidateOnStart();

            builder.Services.AddSingleton<S3ObjectLocator>();
            builder.Services.AddSingleton<S3ObjectDownloader>();
            builder.Services.AddSingleton<S3CircuitBreaker>();
            builder.Services.AddSingleton<ArchiveExtractor>();
            builder.Services.AddSingleton<ServiceInstaller>();
            builder.Services.AddHostedService<PackageMonitorWorker>();
            builder.Services.AddHostedService<ServiceMonitorWorker>();
            builder.Services.AddHostedService<ZenohQueryableWorker>();

            using var host = builder.Build();

            try
            {
                host.Run();
            }
            catch (Exception ex)
            {
                host.Services
                    .GetRequiredService<ILogger<Program>>()
                    .LogCritical(ex, "ServiceBootDaemon 异常终止");
                throw;
            }
        }
    }
}
