using Microsoft.Extensions.Logging;
using Quartz;

namespace WingKitty.Core.Features.Audit;

[DisallowConcurrentExecution]
[JobTimeout("00:05:00")]
public sealed partial class AuditCheckpointJob(
    AuditService auditService,
    ILogger<AuditCheckpointJob> logger) : IJob
{
    public static readonly JobKey Key = new("AuditCheckpoint", "Security");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var checkpoint = await auditService.CreateCheckpointAsync(cancellationToken);
        if (checkpoint is not null)
            LogScheduledCheckpoint(logger, checkpoint.Id, checkpoint.EventCount, checkpoint.Algorithm);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Scheduled audit checkpoint {CheckpointId} sealed {Count} events with {Algorithm}")]
    private static partial void LogScheduledCheckpoint(ILogger logger, Guid checkpointId, int count, string algorithm);
}
