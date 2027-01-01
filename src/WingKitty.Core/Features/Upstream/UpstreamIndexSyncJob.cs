using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Upstream;

[DisallowConcurrentExecution]
[JobTimeout("00:30:00")]
public sealed partial class UpstreamIndexSyncJob(
    UpstreamSyncService syncService,
    IOptions<WingKittyOptions> optionsAccessor,
    ILogger<UpstreamIndexSyncJob> logger) : IJob
{
    public static readonly JobKey Key = new("UpstreamIndexSync", "Upstream");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        if (options.Network.AirGap || !options.Upstream.Enabled)
        {
            LogSyncSkipped(logger, options.Network.AirGap, options.Upstream.Enabled);
            return;
        }

        try
        {
            await syncService.SyncIndexAsync(force: false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSyncJobError(logger, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Skipping scheduled upstream index sync (AirGap={AirGap}, Enabled={Enabled})")]
    private static partial void LogSyncSkipped(ILogger logger, bool airGap, bool enabled);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled upstream index sync failed")]
    private static partial void LogSyncJobError(ILogger logger, Exception exception);
}
