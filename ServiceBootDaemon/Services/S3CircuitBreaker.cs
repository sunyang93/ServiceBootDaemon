using Microsoft.Extensions.Options;
using ServiceBootDaemon.Options;

namespace ServiceBootDaemon.Services
{
    /// <summary>
    /// 基于连续失败次数与冷却时间的简单熔断器。
    /// 连续失败达到阈值后打开；冷却结束后允许一次半开探测，成功则关闭，失败则重新打开。
    /// </summary>
    public sealed class S3CircuitBreaker
    {
        private readonly ILogger<S3CircuitBreaker> logger;
        private readonly int failureThreshold;
        private readonly TimeSpan openDuration;
        private int consecutiveFailures;
        private DateTimeOffset? openUntil;

        public S3CircuitBreaker(
            IOptions<S3Options> options,
            ILogger<S3CircuitBreaker> logger)
        {
            this.logger = logger;
            failureThreshold = Math.Max(1, options.Value.CircuitBreakerFailureThreshold);
            openDuration = TimeSpan.FromSeconds(Math.Max(1, options.Value.CircuitBreakerOpenSeconds));
        }

        public int ConsecutiveFailures => consecutiveFailures;

        public int FailureThreshold => failureThreshold;

        public TimeSpan OpenDuration => openDuration;

        /// <summary>
        /// 熔断器处于打开状态时返回 true，并通过 remaining 返回剩余冷却时间。
        /// 冷却时间已到时返回 false，允许执行半开探测。
        /// </summary>
        public bool ShouldSkip(out TimeSpan remaining)
        {
            var now = DateTimeOffset.UtcNow;
            if (openUntil is null)
            {
                remaining = TimeSpan.Zero;
                return false;
            }

            if (now < openUntil.Value)
            {
                remaining = openUntil.Value - now;
                return true;
            }

            remaining = TimeSpan.Zero;
            logger.LogInformation("S3 熔断等待期结束，开始半开探测。");
            return false;
        }

        public void RecordSuccess()
        {
            bool wasUnhealthy = consecutiveFailures > 0 || openUntil is not null;

            consecutiveFailures = 0;
            openUntil = null;

            if (wasUnhealthy)
            {
                logger.LogInformation("S3 操作成功，熔断器已关闭。");
            }
        }

        public void RecordFailure()
        {
            var now = DateTimeOffset.UtcNow;
            consecutiveFailures++;

            if (openUntil is not null)
            {
                // 冷却期后的半开探测失败，重新打开熔断器。
                openUntil = now + openDuration;
                logger.LogWarning(
                    "S3 半开探测失败，熔断器重新打开 {Seconds} 秒。",
                    openDuration.TotalSeconds);
                return;
            }

            if (consecutiveFailures >= failureThreshold)
            {
                openUntil = now + openDuration;
                logger.LogWarning(
                    "S3 连续失败 {Failures} 次，熔断器打开 {Seconds} 秒。",
                    consecutiveFailures,
                    openDuration.TotalSeconds);
            }
        }
    }
}
