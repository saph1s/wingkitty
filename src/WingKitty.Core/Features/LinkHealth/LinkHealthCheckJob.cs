using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.LinkHealth;

[DisallowConcurrentExecution]
public sealed partial class LinkHealthCheckJob(
    LinkHealthMonitorService monitorService,
    IOptions<WingKittyOptions> optionsAccessor,
    ILogger<LinkHealthCheckJob> logger) : IJob
{
    public static readonly JobKey Key = new("LinkHealthCheck", "Upstream");

    public async Task Execute(IJobExecutionContext context)
    {
        var options = optionsAccessor.Value;
        if (options.Network.AirGap || !options.LinkHealth.Enabled)
            return;

        try
        {
            await monitorService.CheckDueInstallersAsync(cancellationToken: context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogLinkHealthJobFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled link health check failed")]
    private static partial void LogLinkHealthJobFailed(ILogger logger, Exception exception);
}
