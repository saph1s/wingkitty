using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Watchers;

[DisallowConcurrentExecution]
public sealed partial class WatcherPollingJob(
    WatcherService watcherService,
    IOptions<WingKittyOptions> optionsAccessor,
    ILogger<WatcherPollingJob> logger) : IJob
{
    public static readonly JobKey Key = new("ReleaseWatcherPoll", "Upstream");

    public async Task Execute(IJobExecutionContext context)
    {
        var options = optionsAccessor.Value;
        if (options.Network.AirGap || !options.Upstream.Enabled)
            return;

        var executed = await watcherService.PollDueWatchersAsync(context.CancellationToken);
        if (executed > 0)
            LogPolledWatchers(logger, executed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Executed {Count} due release watchers")]
    private static partial void LogPolledWatchers(ILogger logger, int count);
}
