using Microsoft.Extensions.Options;
using ServiceBootDaemon.Options;
using ZenohDotNet.Client;
using ZenohQueryable = ZenohDotNet.Client.Queryable;

namespace ServiceBootDaemon
{
    /// <summary>
    /// 声明 Zenoh Queryable，通过指定 key 返回 appsettings.json 的当前内容。
    /// </summary>
    public sealed class ConfigQueryableWorker(
        IHostEnvironment environment,
        IOptions<ZenohOptions> options,
        ILogger<ConfigQueryableWorker> logger) : BackgroundService
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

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
                            zenohOptions.KeyExpression,
                            query => HandleQuery(query, configPath, zenohOptions.KeyExpression),
                            stoppingToken)
                        .ConfigureAwait(false);

                    logger.LogInformation(
                        "Zenoh 配置查询服务已就绪: Key={KeyExpression}, ConfigFile={ConfigFile}",
                        zenohOptions.KeyExpression,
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
