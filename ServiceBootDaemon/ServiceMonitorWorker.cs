using Microsoft.Extensions.Options;
using ServiceBootDaemon.Options;
using ServiceBootDaemon.Services;

namespace ServiceBootDaemon
{
    /// <summary>
    /// 定时巡检目标系统服务：未安装则创建，已安装但未运行则启动。
    /// </summary>
    public sealed class ServiceMonitorWorker(
        ILogger<ServiceMonitorWorker> logger,
        ServiceInstaller serviceInstaller,
        IOptions<ServiceMonitorOptions> options) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var checkInterval = TimeSpan.FromSeconds(options.Value.CheckIntervalSeconds);
            using var timer = new PeriodicTimer(checkInterval);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await serviceInstaller.EnsureServiceRunningAsync(stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "服务状态巡检失败，等待下次巡检（{Seconds} 秒后）",
                        checkInterval.TotalSeconds);
                }

                try
                {
                    if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
