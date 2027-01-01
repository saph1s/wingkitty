using Microsoft.Extensions.Logging;
using Quartz;

namespace WingKitty.Core.Features.Uploads;

[DisallowConcurrentExecution]
[JobTimeout("00:05:00")]
public sealed partial class ExpiredUploadCleanupJob(
    UploadService uploadService,
    ILogger<ExpiredUploadCleanupJob> logger) : IJob
{
    public static readonly JobKey Key = new("ExpiredUploadCleanup", "Storage");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var cleaned = await uploadService.CleanupExpiredSessionsAsync(cancellationToken);
        if (cleaned > 0)
            LogCleanedExpiredUploads(logger, cleaned);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cleaned up {Count} expired chunked upload sessions")]
    private static partial void LogCleanedExpiredUploads(ILogger logger, int count);
}
