using Microsoft.Extensions.Logging;
using Quartz;

namespace WingKitty.Core.Features.Audit;

[DisallowConcurrentExecution]
public sealed partial class AuditCheckpointJob(
    AuditService auditService,
    ILogger<AuditCheckpointJob> logger) : IJob
{
    public static readonly JobKey Key = new("AuditCheckpoint", "Security");

    public async Task Execute(IJobExecutionContext context)
    {
        var checkpoint = await auditService.CreateCheckpointAsync(context.CancellationToken);
        if (checkpoint is not null)
            LogScheduledCheckpoint(logger, checkpoint.Id, checkpoint.EventCount, checkpoint.Algorithm);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Scheduled audit checkpoint {CheckpointId} sealed {Count} events with {Algorithm}")]
    private static partial void LogScheduledCheckpoint(ILogger logger, Guid checkpointId, int count, string algorithm);
}
