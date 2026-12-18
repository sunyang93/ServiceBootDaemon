using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ServiceBootDaemon.Options;
using ZenohDotNet.Client;
using ZenohQueryable = ZenohDotNet.Client.Queryable;

namespace ServiceBootDaemon
{
    /// <summary>
    /// 声明 Zenoh Queryable，通过指定 key 返回 appsettings.json 的当前内容。
    /// </summary>
    public sealed class ZenohQueryableWorker(
        IHostEnvironment environment,
        IOptions<ZenohOptions> options,
        ILogger<ZenohQueryableWorker> logger) : BackgroundService
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
        private static readonly JsonSerializerOptions ProcessInfoJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var zenohOptions = options.Value;
            var configPath = Path.Combine(environment.ContentRootPath, "appsettings.json");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using Session session = await OpenSessionAsync(
                            zenohOptions.ConfigJson,
                            stoppingToken)
                        .ConfigureAwait(false);

                    await using ZenohQueryable queryable = await session.DeclareQueryableAsync(
                            zenohOptions.AppSettingKeyExpression,
                            query => HandleQuery(query, configPath, zenohOptions.AppSettingKeyExpression),
                            stoppingToken)
                        .ConfigureAwait(false);

                    await using ZenohQueryable processInfoQueryable = await session.DeclareQueryableAsync(
                            zenohOptions.ProcessInfoKeyExpression,
                            query => HandleProcessInfoQuery(query, zenohOptions.ProcessInfoKeyExpression),
                            stoppingToken)
                        .ConfigureAwait(false);

                    // LivelinessToken 在 Session 存活期间表示本服务在线，释放或进程退出时自动消失。
                    await using LivelinessToken livelinessToken = await session.DeclareLivelinessTokenAsync(
                            zenohOptions.LivelinessKeyExpression,
                            stoppingToken)
                        .ConfigureAwait(false);

                    logger.LogInformation(
                        "Zenoh 服务已就绪: ConfigKey={KeyExpression}, ProcessInfoKey={ProcessInfoKeyExpression}, LivelinessKey={LivelinessKeyExpression}, ConfigFile={ConfigFile}",
                        zenohOptions.AppSettingKeyExpression,
                        zenohOptions.ProcessInfoKeyExpression,
                        zenohOptions.LivelinessKeyExpression,
                        configPath);

                    // 保持 Session 和 Queryable 存活，直到宿主停止。
                    await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Zenoh 配置查询服务运行失败，{Seconds} 秒后重试",
                        RetryDelay.TotalSeconds);

                    try
                    {
                        await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private void HandleQuery(Query query, string configPath, string keyExpression)
        {
            try
            {
                if (!File.Exists(configPath))
                {
                    logger.LogWarning("appsettings.json 不存在，无法响应配置查询: {ConfigFile}", configPath);
                    return;
                }

                // 在 Queryable 回调返回前同步完成应答，避免回调结束后 Query 已失效。
                string content = File.ReadAllText(configPath, System.Text.Encoding.UTF8);

                query.Reply(keyExpression, content);

                logger.LogDebug(
                    "已响应 Zenoh 配置查询: Selector={Selector}, ConfigFile={ConfigFile}",
                    query.Selector,
                    configPath);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "读取 appsettings.json 或响应 Zenoh 查询失败: {ConfigFile}", configPath);
            }
        }

        private void HandleProcessInfoQuery(Query query, string keyExpression)
        {
            try
            {
                string json = JsonSerializer.Serialize(
                    CollectProcessInfo(),
                    ProcessInfoJsonOptions);

                query.Reply(keyExpression, json);

                logger.LogDebug(
                    "已响应 Zenoh 进程信息查询: Selector={Selector}",
                    query.Selector);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "读取进程信息或响应 Zenoh 查询失败");
            }
        }

        private static ProcessInfoSnapshot CollectProcessInfo()
        {
            using Process process = Process.GetCurrentProcess();
            process.Refresh();

            string? processName = null;
            try
            {
                processName = process.ProcessName;
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or NotSupportedException
                or Win32Exception)
            {
            }

            DateTime? startTimeUtc = null;
            double? uptimeSeconds = null;
            try
            {
                startTimeUtc = process.StartTime.ToUniversalTime();
                uptimeSeconds = Math.Max(
                    0,
                    (DateTimeOffset.UtcNow - new DateTimeOffset(startTimeUtc.Value)).TotalSeconds);
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or NotSupportedException
                or Win32Exception)
            {
            }

            long? workingSetBytes = null;
            try
            {
                workingSetBytes = process.WorkingSet64;
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or NotSupportedException
                or Win32Exception)
            {
            }

            long? privateMemoryBytes = null;
            try
            {
                privateMemoryBytes = process.PrivateMemorySize64;
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or NotSupportedException
                or Win32Exception)
            {
            }

            int? threadCount = null;
            try
            {
                threadCount = process.Threads.Count;
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or NotSupportedException
                or Win32Exception)
            {
            }

            double? totalProcessorTimeSeconds = null;
            try
            {
                totalProcessorTimeSeconds = process.TotalProcessorTime.TotalSeconds;
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or NotSupportedException
                or Win32Exception)
            {
            }

            return new ProcessInfoSnapshot(
                ProcessId: Environment.ProcessId,
                ProcessName: processName,
                ExecutablePath: Environment.ProcessPath,
                CommandLine: Environment.CommandLine,
                MachineName: Environment.MachineName,
                UserName: Environment.UserName,
                StartTimeUtc: startTimeUtc,
                UptimeSeconds: uptimeSeconds,
                WorkingSetBytes: workingSetBytes,
                PrivateMemoryBytes: privateMemoryBytes,
                ThreadCount: threadCount,
                TotalProcessorTimeSeconds: totalProcessorTimeSeconds,
                OperatingSystem: RuntimeInformation.OSDescription,
                OsArchitecture: RuntimeInformation.OSArchitecture.ToString(),
                ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString(),
                FrameworkDescription: RuntimeInformation.FrameworkDescription,
                ProcessorCount: Environment.ProcessorCount,
                Is64BitProcess: Environment.Is64BitProcess);
        }

        public sealed record ProcessInfoSnapshot(
            int ProcessId,
            string? ProcessName,
            string? ExecutablePath,
            string? CommandLine,
            string MachineName,
            string UserName,
            DateTime? StartTimeUtc,
            double? UptimeSeconds,
            long? WorkingSetBytes,
            long? PrivateMemoryBytes,
            int? ThreadCount,
            double? TotalProcessorTimeSeconds,
            string OperatingSystem,
            string OsArchitecture,
            string ProcessArchitecture,
            string FrameworkDescription,
            int ProcessorCount,
            bool Is64BitProcess);

        private static Task<Session> OpenSessionAsync(
            string? configJson,
            CancellationToken cancellationToken)
        {
            return string.IsNullOrWhiteSpace(configJson)
                ? Session.OpenAsync(cancellationToken)
                : Session.OpenAsync(configJson, cancellationToken);
        }
    }
}
