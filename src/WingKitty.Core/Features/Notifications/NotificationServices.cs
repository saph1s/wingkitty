using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Notifications;
using WingKitty.Core.Options;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Notifications;

public sealed class NotificationRuleService(
    AppDbContext db,
    IEnvelopeEncryptor encryptor,
    NotificationDispatcher dispatcher,
    TimeProvider timeProvider)
{
    public const string SecretMaskPlaceholder = "••••••••";
    internal const string EnvelopePurpose = "NotificationRuleConfig";

    private static readonly NotificationProviderDescriptor[] ProviderCatalog =
    [
        new(
            "webhook",
            "HTTP Webhook (HMAC)",
            "Generic JSON webhook with optional HMAC-SHA256 signing (X-WingKitty-Signature-256) and custom headers.",
            [
                new("url", "Target URL", "url", Required: true, IsSecret: false,
                    Placeholder: "hooks.example.com/wingkitty"),
                new("secret", "HMAC-SHA256 Secret", "password", Required: false, IsSecret: true),
                new("customHeaderName", "Custom Header Name", "text", Required: false, IsSecret: false,
                    Placeholder: "Authorization"),
                new("customHeaderValue", "Custom Header Value", "password", Required: false, IsSecret: true),
            ]),
        new(
            "slack",
            "Slack / Zulip / Mattermost",
            "Slack-compatible Incoming Webhook supporting custom URLs (Slack, Zulip, Mattermost, Rocket.Chat).",
            [
                new("webhookUrl", "Incoming Webhook URL", "url", Required: true, IsSecret: true,
                    Placeholder: "zulip.example.com/api/v1/external/slack_incoming"),
                new("channel", "Channel / Stream (optional)", "text", Required: false, IsSecret: false,
                    Placeholder: "#winget-ops"),
                new("username", "Bot Username", "text", Required: false, IsSecret: false, Placeholder: "WingKitty"),
            ]),
        new(
            "discord",
            "Discord Webhook",
            "Discord channel webhook with color-coded embeds for package approvals, promotions, and quarantine alerts.",
            [
                new("webhookUrl", "Discord Webhook URL", "url", Required: true, IsSecret: true,
                    Placeholder: "discord.com/api/webhooks/..."),
                new("username", "Bot Username", "text", Required: false, IsSecret: false, Placeholder: "WingKitty"),
            ]),
        new(
            "smtp",
            "Email (SMTP)",
            "Standard SMTP relay with strict STARTTLS / TLS and optional authentication via MailKit.",
            [
                new("host", "SMTP Host", "text", Required: true, IsSecret: false, Placeholder: "smtp.example.com"),
                new("port", "SMTP Port", "number", Required: false, IsSecret: false, Placeholder: "587"),
                new("useTls", "Require TLS / STARTTLS", "boolean", Required: false, IsSecret: false,
                    Placeholder: "true"),
                new("username", "Username", "text", Required: false, IsSecret: false),
                new("password", "Password", "password", Required: false, IsSecret: true),
                new("fromAddress", "From Address", "email", Required: true, IsSecret: false,
                    Placeholder: "wingkitty@example.com"),
                new("toAddresses", "Recipients (comma-separated)", "text", Required: true, IsSecret: false,
                    Placeholder: "secops@example.com, it@example.com"),
                new("subjectPrefix", "Subject Prefix", "text", Required: false, IsSecret: false,
                    Placeholder: "[WingKitty]"),
            ]),
    ];

    public static IReadOnlyList<NotificationProviderDescriptor> GetProviders() => ProviderCatalog;

    public static NotificationProviderDescriptor? FindProvider(string providerKey) =>
        ProviderCatalog.FirstOrDefault(p =>
            p.ProviderKey.Equals(providerKey.Trim(), StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<NotificationRuleDto>> ListRulesAsync(CancellationToken cancellationToken = default)
    {
        var rules = await db.Webhooks
            .AsNoTracking()
            .OrderByDescending(w => w.CreatedAt)
            .Take(200)
            .ToListAsync(cancellationToken);

        var feedIds = rules.Where(r => r.FeedId.HasValue).Select(r => r.FeedId!.Value).Distinct().ToArray();
        var feedSlugs = feedIds.Length > 0
            ? await db.Feeds
                .AsNoTracking()
                .Where(f => feedIds.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, f => f.Slug, cancellationToken)
            : new Dictionary<Guid, string>();

        var result = new List<NotificationRuleDto>(rules.Count);
        foreach (var rule in rules)
        {
            var masked = await DecryptAndMaskConfigAsync(rule, cancellationToken);
            result.Add(new NotificationRuleDto(
                rule.Id,
                rule.Name,
                rule.Provider,
                masked,
                rule.SubscribedEvents,
                rule.FeedId,
                rule.FeedId.HasValue ? feedSlugs.GetValueOrDefault(rule.FeedId.Value) : null,
                rule.Enabled,
                rule.CreatedAt));
        }

        return result;
    }

    public async Task<NotificationRuleDto> CreateRuleAsync(
        SaveNotificationRuleCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = ValidateRuleCommand(command, existingConfig: null, out var mergedConfig, out var events);

        if (command.FeedId.HasValue && !await db.Feeds.AnyAsync(f => f.Id == command.FeedId.Value, cancellationToken))
            throw new KeyNotFoundException($"Feed '{command.FeedId}' was not found.");

        var configJson = JsonSerializer.Serialize(mergedConfig);
        var encrypted = await encryptor.EncryptStringAsync(configJson, EnvelopePurpose, cancellationToken);

        var entity = new Webhook
        {
            Name = command.Name.Trim(),
            Provider = provider.ProviderKey,
            EncryptedConfigJson = encrypted,
            SubscribedEvents = events,
            FeedId = command.FeedId,
            Enabled = command.Enabled,
            CreatedAt = timeProvider.GetUtcNow(),
        };

        db.Webhooks.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        return await MapRuleDtoAsync(entity, cancellationToken);
    }

    public async Task<NotificationRuleDto> UpdateRuleAsync(
        Guid ruleId,
        SaveNotificationRuleCommand command,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == ruleId, cancellationToken)
                     ?? throw new KeyNotFoundException($"Notification rule '{ruleId}' was not found.");

        var existingJson =
            await encryptor.DecryptStringAsync(entity.EncryptedConfigJson, EnvelopePurpose, cancellationToken);
        var existingConfig = NotificationChannelHelpers.ParseConfig(existingJson);

        var provider = ValidateRuleCommand(command, existingConfig, out var mergedConfig, out var events);

        if (command.FeedId.HasValue && !await db.Feeds.AnyAsync(f => f.Id == command.FeedId.Value, cancellationToken))
            throw new KeyNotFoundException($"Feed '{command.FeedId}' was not found.");

        entity.Name = command.Name.Trim();
        entity.Provider = provider.ProviderKey;
        entity.EncryptedConfigJson = await encryptor.EncryptStringAsync(
            JsonSerializer.Serialize(mergedConfig), EnvelopePurpose, cancellationToken);
        entity.SubscribedEvents = events;
        entity.FeedId = command.FeedId;
        entity.Enabled = command.Enabled;

        await db.SaveChangesAsync(cancellationToken);
        return await MapRuleDtoAsync(entity, cancellationToken);
    }

    public async Task DeleteRuleAsync(Guid ruleId, CancellationToken cancellationToken = default)
    {
        var entity = await db.Webhooks.FirstOrDefaultAsync(w => w.Id == ruleId, cancellationToken)
                     ?? throw new KeyNotFoundException($"Notification rule '{ruleId}' was not found.");

        db.Webhooks.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<NotificationDeliveryDto>> GetDeliveriesAsync(
        Guid ruleId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var exists = await db.Webhooks.AsNoTracking().AnyAsync(w => w.Id == ruleId, cancellationToken);
        if (!exists)
            throw new KeyNotFoundException($"Notification rule '{ruleId}' was not found.");

        var capped = Math.Clamp(limit, 1, 200);
        return await db.WebhookDeliveries
            .AsNoTracking()
            .Where(d => d.WebhookId == ruleId)
            .OrderByDescending(d => d.AttemptedAt)
            .Take(capped)
            .Select(d => new NotificationDeliveryDto(
                d.Id,
                d.WebhookId,
                d.EventType,
                d.PayloadJson,
                d.HttpStatusCode,
                d.Succeeded,
                d.ErrorMessage,
                d.AttemptedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<NotificationDeliveryDto> SendTestAsync(
        Guid ruleId,
        CancellationToken cancellationToken = default)
    {
        var rule = await db.Webhooks
                       .AsNoTracking()
                       .FirstOrDefaultAsync(w => w.Id == ruleId, cancellationToken)
                   ?? throw new KeyNotFoundException($"Notification rule '{ruleId}' was not found.");

        var evt = new NotificationEvent(
            NotificationEventTypes.NotificationTest,
            "WingKitty Test Notification",
            $"Test event dispatched to rule '{rule.Name}' ({rule.Provider}).",
            timeProvider.GetUtcNow(),
            new Dictionary<string, string>
            {
                ["Rule"] = rule.Name,
                ["Provider"] = rule.Provider,
            });

        return await dispatcher.DeliverToSingleRuleAsync(rule, evt, maxAttempts: 1, cancellationToken);
    }

    private static NotificationProviderDescriptor ValidateRuleCommand(
        SaveNotificationRuleCommand command,
        Dictionary<string, string>? existingConfig,
        out Dictionary<string, string> mergedConfig,
        out string[] normalizedEvents)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
            throw new ArgumentException("Notification rule name is required.");

        var provider = FindProvider(command.Provider)
                       ?? throw new ArgumentException($"Unsupported notification provider '{command.Provider}'.");

        mergedConfig = MergeProviderConfig(provider, command.Config, existingConfig);
        normalizedEvents = NormalizeSubscribedEvents(command.SubscribedEvents);
        return provider;
    }

    private static Dictionary<string, string> MergeProviderConfig(
        NotificationProviderDescriptor provider,
        Dictionary<string, string> incomingConfig,
        Dictionary<string, string>? existingConfig)
    {
        var destinationChanged = existingConfig is not null &&
                                 HasSensitiveDestinationChanged(provider.ProviderKey, incomingConfig, existingConfig);

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in provider.Fields)
        {
            incomingConfig.TryGetValue(field.Name, out var incoming);
            var trimmed = incoming?.Trim();

            if (field.IsSecret && existingConfig is not null && trimmed == SecretMaskPlaceholder)
            {
                if (destinationChanged)
                {
                    throw new ArgumentException(
                        $"Changing the destination or TLS settings for provider '{provider.ProviderKey}' requires re-entering secret field '{field.Name}' (or clearing it).");
                }

                if (existingConfig.TryGetValue(field.Name, out var preserved))
                {
                    merged[field.Name] = preserved;
                    continue;
                }
            }

            if (!string.IsNullOrEmpty(trimmed))
                merged[field.Name] = trimmed;
            else if (field.Required)
                throw new ArgumentException($"Provider '{provider.ProviderKey}' requires field '{field.Name}'.");
        }

        if (provider.ProviderKey.Equals("webhook", StringComparison.OrdinalIgnoreCase) &&
            merged.TryGetValue("customHeaderName", out var hdrName) &&
            merged.TryGetValue("customHeaderValue", out var hdrVal))
        {
            NotificationChannelHelpers.ValidateCustomHeader(hdrName, hdrVal);
        }

        return merged;
    }

    private static bool HasSensitiveDestinationChanged(
        string providerKey,
        Dictionary<string, string> incomingConfig,
        Dictionary<string, string> existingConfig)
    {
        if (providerKey.Equals("webhook", StringComparison.OrdinalIgnoreCase))
            return FieldChanged(incomingConfig, existingConfig, "url", null, StringComparison.OrdinalIgnoreCase);

        if (providerKey.Equals("smtp", StringComparison.OrdinalIgnoreCase))
        {
            var hostChanged = FieldChanged(incomingConfig, existingConfig, "host", null,
                StringComparison.OrdinalIgnoreCase);
            var portChanged = FieldChanged(incomingConfig, existingConfig, "port", "587", StringComparison.Ordinal);
            var existingTls = !string.Equals(
                GetNormalizedField(existingConfig, "useTls", "true"), "false", StringComparison.OrdinalIgnoreCase);
            var incomingTls = !string.Equals(
                GetNormalizedField(incomingConfig, "useTls", "true"), "false", StringComparison.OrdinalIgnoreCase);
            return hostChanged || portChanged || (existingTls && !incomingTls);
        }

        return false;
    }

    private static bool FieldChanged(
        Dictionary<string, string> incomingConfig,
        Dictionary<string, string> existingConfig,
        string fieldName,
        string? defaultValue,
        StringComparison comparison) =>
        !string.Equals(
            GetNormalizedField(incomingConfig, fieldName, defaultValue),
            GetNormalizedField(existingConfig, fieldName, defaultValue),
            comparison);

    private static string GetNormalizedField(
        Dictionary<string, string> config,
        string fieldName,
        string? defaultValue) =>
        config.TryGetValue(fieldName, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val.Trim()
            : defaultValue ?? string.Empty;

    private static string[] NormalizeSubscribedEvents(IReadOnlyList<string> rawEvents)
    {
        var normalized = rawEvents
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (normalized.Length == 0)
            normalized = ["*"];

        var invalid = normalized.Where(e => !NotificationEventTypes.ValidSet.Contains(e)).ToArray();
        if (invalid.Length > 0)
            throw new ArgumentException($"Unknown notification event type(s): {string.Join(", ", invalid)}.");

        return normalized;
    }

    private async Task<NotificationRuleDto> MapRuleDtoAsync(Webhook entity, CancellationToken cancellationToken)
    {
        var masked = await DecryptAndMaskConfigAsync(entity, cancellationToken);
        string? feedSlug = null;
        if (entity.FeedId.HasValue)
        {
            feedSlug = await db.Feeds
                .AsNoTracking()
                .Where(f => f.Id == entity.FeedId.Value)
                .Select(f => f.Slug)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return new NotificationRuleDto(
            entity.Id,
            entity.Name,
            entity.Provider,
            masked,
            entity.SubscribedEvents,
            entity.FeedId,
            feedSlug,
            entity.Enabled,
            entity.CreatedAt);
    }

    private async Task<Dictionary<string, string>> DecryptAndMaskConfigAsync(
        Webhook entity,
        CancellationToken cancellationToken)
    {
        var raw = await encryptor.DecryptStringAsync(entity.EncryptedConfigJson, EnvelopePurpose, cancellationToken);
        var parsed = NotificationChannelHelpers.ParseConfig(raw);
        var descriptor = FindProvider(entity.Provider);
        var secretKeys = descriptor?.Fields.Where(f => f.IsSecret).Select(f => f.Name)
                             .ToHashSet(StringComparer.OrdinalIgnoreCase)
                         ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var masked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in parsed)
            masked[key] = secretKeys.Contains(key) && !string.IsNullOrEmpty(value) ? SecretMaskPlaceholder : value;

        return masked;
    }
}

public sealed record QueuedNotification(NotificationEvent Event, Guid? FeedId);

/// <summary>
/// Non-blocking bounded queue for asynchronous outbound notification delivery so HTTP publish,
/// approval, and promotion requests never stall waiting on external webhooks or SMTP relays.
/// </summary>
public sealed partial class NotificationDispatchChannel(ILogger<NotificationDispatchChannel> logger)
{
    private readonly Channel<QueuedNotification> _channel = Channel.CreateBounded<QueuedNotification>(
        new BoundedChannelOptions(1_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    public ChannelReader<QueuedNotification> Reader => _channel.Reader;

    public void Enqueue(NotificationEvent notification, Guid? feedId)
    {
        if (!_channel.Writer.TryWrite(new QueuedNotification(notification, feedId)))
            LogQueueFull(logger, notification.EventType);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification queue full; dropped event '{EventType}'")]
    private static partial void LogQueueFull(ILogger logger, string eventType);
}

public sealed partial class NotificationBackgroundWorker(
    NotificationDispatchChannel queue,
    IServiceScopeFactory scopeFactory,
    ILogger<NotificationBackgroundWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<NotificationDispatcher>();
                await dispatcher.DispatchAsync(item.Event, item.FeedId, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogWorkerError(logger, item.Event.EventType, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background notification worker failed for event '{EventType}'")]
    private static partial void LogWorkerError(ILogger logger, string eventType, Exception ex);
}

public sealed partial class NotificationDispatcher(
    AppDbContext db,
    IEnumerable<INotificationChannel> channels,
    IEnvelopeEncryptor encryptor,
    IOptions<WingKittyOptions> options,
    TimeProvider timeProvider,
    ILogger<NotificationDispatcher> logger)
{
    private readonly Dictionary<string, INotificationChannel> _channels = channels.ToDictionary(
        c => c.ProviderKey, StringComparer.OrdinalIgnoreCase);

    public async Task DispatchAsync(
        NotificationEvent notification,
        Guid? feedId = null,
        CancellationToken cancellationToken = default)
    {
        var matchingRules = await db.Webhooks
            .AsNoTracking()
            .Where(w => w.Enabled && (w.FeedId == null || (feedId != null && w.FeedId == feedId)))
            .ToListAsync(cancellationToken);

        var subscribed = matchingRules
            .Where(w => w.SubscribedEvents.Length == 0 ||
                        w.SubscribedEvents.Contains("*", StringComparer.Ordinal) ||
                        w.SubscribedEvents.Contains(notification.EventType, StringComparer.Ordinal))
            .ToArray();

        if (subscribed.Length == 0)
            return;

        var maxAttempts = Math.Clamp(options.Value.Notifications.MaxRetries, 1, 5);
        foreach (var rule in subscribed)
        {
            try
            {
                await DeliverToSingleRuleAsync(rule, notification, maxAttempts, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogDispatchFailed(logger, rule.Name, notification.EventType, ex);
            }
        }
    }

    public async Task<NotificationDeliveryDto> DeliverToSingleRuleAsync(
        Webhook rule,
        NotificationEvent notification,
        int maxAttempts,
        CancellationToken cancellationToken = default)
    {
        var payloadJson = GenericWebhookChannel.BuildPayloadJson(notification);
        if (!_channels.TryGetValue(rule.Provider, out var channel))
        {
            return await RecordDeliveryAsync(
                rule.Id,
                notification.EventType,
                payloadJson,
                httpStatus: null,
                succeeded: false,
                errorMessage: $"No notification channel registered for provider '{rule.Provider}'.",
                cancellationToken);
        }

        var (configJson, decryptError) = await TryDecryptRuleConfigAsync(rule.EncryptedConfigJson, cancellationToken);
        if (configJson is null)
        {
            return await RecordDeliveryAsync(
                rule.Id, notification.EventType, payloadJson, null, false, decryptError, cancellationToken);
        }

        var (succeeded, lastStatus, lastError) = await ExecuteDeliveryWithRetriesAsync(
            channel, rule.Provider, configJson, notification, Math.Max(1, maxAttempts), cancellationToken);

        return await RecordDeliveryAsync(
            rule.Id, notification.EventType, payloadJson, lastStatus, succeeded, lastError, cancellationToken);
    }

    private async Task<(string? ConfigJson, string? Error)> TryDecryptRuleConfigAsync(
        string encryptedConfigJson,
        CancellationToken cancellationToken)
    {
        try
        {
            var decrypted = await encryptor.DecryptStringAsync(
                encryptedConfigJson, NotificationRuleService.EnvelopePurpose, cancellationToken);
            return (decrypted, null);
        }
        catch (Exception ex)
        {
            return (null, $"Config decryption failed: {NotificationChannelHelpers.SanitizeErrorMessage(ex.Message)}");
        }
    }

    private static async Task<(bool Succeeded, int? StatusCode, string? ErrorMessage)> ExecuteDeliveryWithRetriesAsync(
        INotificationChannel channel,
        string provider,
        string configJson,
        NotificationEvent notification,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        int? lastStatus = null;
        string? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var outcome = await TrySingleAttemptAsync(channel, provider, configJson, notification, cancellationToken);
            if (outcome.Succeeded)
                return (true, outcome.StatusCode, null);

            lastStatus = outcome.StatusCode;
            lastError = outcome.ErrorMessage;
            if (!outcome.ShouldRetry || attempt >= maxAttempts)
                break;

            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
        }

        return (false, lastStatus, lastError);
    }

    private static async Task<AttemptOutcome> TrySingleAttemptAsync(
        INotificationChannel channel,
        string provider,
        string configJson,
        NotificationEvent notification,
        CancellationToken cancellationToken)
    {
        try
        {
            await channel.SendAsync(configJson, notification, cancellationToken);
            var status = provider.Equals("smtp", StringComparison.OrdinalIgnoreCase) ? 250 : 200;
            return new AttemptOutcome(true, status, null, false);
        }
        catch (NotificationHttpException ex)
        {
            var retry = ex.StatusCode is >= 500 or 429;
            return new AttemptOutcome(false, ex.StatusCode, NotificationChannelHelpers.SanitizeErrorMessage(ex.Message),
                retry);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new AttemptOutcome(false, null, NotificationChannelHelpers.SanitizeErrorMessage(ex.Message), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AttemptOutcome(false, null, NotificationChannelHelpers.SanitizeErrorMessage(ex.Message), true);
        }
    }

    private async Task<NotificationDeliveryDto> RecordDeliveryAsync(
        Guid webhookId,
        string eventType,
        string payloadJson,
        int? httpStatus,
        bool succeeded,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        var sanitizedError = string.IsNullOrWhiteSpace(errorMessage)
            ? null
            : NotificationChannelHelpers.SanitizeErrorMessage(errorMessage);

        var delivery = new WebhookDelivery
        {
            Id = Guid.CreateVersion7(timeProvider.GetUtcNow()),
            WebhookId = webhookId,
            EventType = eventType,
            PayloadJson = payloadJson,
            HttpStatusCode = httpStatus,
            Succeeded = succeeded,
            ErrorMessage = sanitizedError,
            AttemptedAt = timeProvider.GetUtcNow(),
        };

        db.WebhookDeliveries.Add(delivery);
        await db.SaveChangesAsync(cancellationToken);

        return new NotificationDeliveryDto(
            delivery.Id,
            delivery.WebhookId,
            delivery.EventType,
            delivery.PayloadJson,
            delivery.HttpStatusCode,
            delivery.Succeeded,
            delivery.ErrorMessage,
            delivery.AttemptedAt);
    }

    private readonly record struct AttemptOutcome(
        bool Succeeded,
        int? StatusCode,
        string? ErrorMessage,
        bool ShouldRetry);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to dispatch notification rule '{RuleName}' for event '{EventType}'")]
    private static partial void LogDispatchFailed(ILogger logger, string ruleName, string eventType, Exception ex);
}
