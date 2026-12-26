namespace WingKitty.Core.Notifications;

public sealed record NotificationEvent(
    string EventType,
    string Title,
    string Message,
    DateTimeOffset OccurredAt,
    IReadOnlyDictionary<string, string>? Metadata = null);

public interface INotificationChannel
{
    string ProviderKey { get; }

    Task SendAsync(
        string configJson,
        NotificationEvent notification,
        CancellationToken cancellationToken = default);
}
