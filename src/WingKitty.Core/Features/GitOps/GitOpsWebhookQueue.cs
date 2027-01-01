using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace WingKitty.Core.Features.GitOps;

public sealed record GitOpsWebhookWorkItem(
    Guid RepositoryId,
    string? CommitSha,
    IReadOnlyList<string> ChangedYamlPaths);

/// <summary>
/// Bounded in-process delivery deduplication cache and asynchronous background queue for accepted
/// GitOps webhook deliveries so webhook endpoints can reply <c>202 Accepted</c> promptly.
/// </summary>
public sealed class GitOpsWebhookChannel(TimeProvider timeProvider)
{
    private const int MaxQueueCapacity = 256;
    private const int MaxCachedDeliveries = 2048;
    private static readonly TimeSpan DeliveryTtl = TimeSpan.FromHours(24);

    private readonly Channel<GitOpsWebhookWorkItem> _channel =
        Channel.CreateBounded<GitOpsWebhookWorkItem>(new BoundedChannelOptions(MaxQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });

    private readonly ConcurrentDictionary<string, DateTimeOffset> _seenDeliveries = new(StringComparer.Ordinal);

    public ChannelReader<GitOpsWebhookWorkItem> Reader => _channel.Reader;

    public bool TryRegisterDelivery(Guid repositoryId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId))
            return true;

        var now = timeProvider.GetUtcNow();
        if (_seenDeliveries.Count > MaxCachedDeliveries)
            PruneExpired(now);

        var key = $"{repositoryId:N}:{deliveryId.Trim()}";
        if (_seenDeliveries.TryGetValue(key, out var expiresAt) && expiresAt > now)
            return false;

        _seenDeliveries[key] = now.Add(DeliveryTtl);
        return true;
    }

    public bool TryEnqueue(GitOpsWebhookWorkItem item) => _channel.Writer.TryWrite(item);

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var (key, expiresAt) in _seenDeliveries)
        {
            if (expiresAt <= now)
                _seenDeliveries.TryRemove(key, out _);
        }

        if (_seenDeliveries.Count > MaxCachedDeliveries)
            _seenDeliveries.Clear();
    }
}

public sealed partial class GitOpsWebhookWorker(
    GitOpsWebhookChannel channel,
    IServiceScopeFactory scopeFactory,
    ILogger<GitOpsWebhookWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in channel.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var gitOps = scope.ServiceProvider.GetRequiredService<GitOpsSyncService>();
                await gitOps.ExecuteQueuedWebhookSyncAsync(
                    item.RepositoryId,
                    item.CommitSha,
                    item.ChangedYamlPaths,
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogQueuedSyncFailed(logger, ex, item.RepositoryId, item.CommitSha);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Background GitOps webhook sync failed for repository {RepositoryId} (commit {CommitSha})")]
    private static partial void LogQueuedSyncFailed(
        ILogger logger, Exception exception, Guid repositoryId, string? commitSha);
}
