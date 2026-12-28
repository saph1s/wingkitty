using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Audit;

/// <summary>
/// Tamper-evident audit log backed by a strictly ordered <c>SHA-512</c> cryptographic hash chain
/// (<see cref="AuditEvent.SequenceNumber"/>) and periodic <c>ML-DSA-65</c> / <c>ES384</c> signed
/// checkpoints via <see cref="ISigningKeyProvider"/>.
/// Supports SIEM export in JSON Lines (JSONL) and RFC 5424 Syslog formats.
/// </summary>
public sealed partial class AuditService(
    AppDbContext db,
    ISigningKeyProvider signingKeyProvider,
    TimeProvider timeProvider,
    ILogger<AuditService> logger)
{
    public const string GenesisHash = "GENESIS";
    private const long AuditChainAdvisoryLockId = 749182640192837468L;
    private const int VerifyBatchSize = 2_000;

    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    public async Task<AuditEventDto> RecordAsync(
        AuditRecordRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Action);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ResourceType);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ResourceId);

        var detailsJson = SerializeSafeDetailsJson(request.Details);

        var isRelational = db.Database.IsRelational();
        var ownsTransaction = isRelational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({AuditChainAdvisoryLockId})",
                cancellationToken);
        }

        var prev = await db.AuditEvents
            .AsNoTracking()
            .OrderByDescending(e => e.SequenceNumber)
            .Select(e => new { e.SequenceNumber, e.EntryHashSha512 })
            .FirstOrDefaultAsync(cancellationToken);

        var nextSequence = (prev?.SequenceNumber ?? 0L) + 1L;
        var now = timeProvider.GetUtcNow();
        // Normalize to microsecond precision to match PostgreSQL timestamptz storage identically on verification.
        var truncatedTicks = now.UtcTicks - (now.UtcTicks % 10);
        var normalizedTimestamp = new DateTimeOffset(truncatedTicks, TimeSpan.Zero);

        var evt = new AuditEvent
        {
            Id = Guid.CreateVersion7(normalizedTimestamp),
            SequenceNumber = nextSequence,
            Timestamp = normalizedTimestamp,
            ActorUserId = request.ActorUserId,
            ActorName = request.ActorName?.Trim(),
            Action = request.Action.Trim(),
            ResourceType = request.ResourceType.Trim(),
            ResourceId = request.ResourceId.Trim(),
            DetailsJson = detailsJson,
            SourceIp = request.SourceIp?.Trim(),
            PreviousHashSha512 = string.IsNullOrWhiteSpace(prev?.EntryHashSha512) ? GenesisHash : prev.EntryHashSha512,
        };
        evt.EntryHashSha512 = ComputeEntryHashSha512(evt);

        db.AuditEvents.Add(evt);
        await db.SaveChangesAsync(cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        LogAuditEvent(logger, evt.Action, evt.ResourceType, evt.ResourceId, evt.ActorName ?? "system",
            evt.SourceIp ?? "-");

        return ToDto(evt);
    }

    public async Task<AuditEventPageDto> QueryEventsAsync(
        AuditEventQuery query,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);

        var baseQuery = BuildFilteredQuery(query);
        var totalCount = await baseQuery.CountAsync(cancellationToken);

        var rows = await baseQuery
            .OrderByDescending(e => e.SequenceNumber)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new AuditEventPageDto(rows.Select(ToDto).ToArray(), totalCount, page, pageSize);
    }

    public async Task<IReadOnlyList<AuditCheckpointDto>> ListCheckpointsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var capped = Math.Clamp(limit, 1, 200);
        var rows = await db.AuditCheckpoints
            .AsNoTracking()
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .Take(capped)
            .ToListAsync(cancellationToken);

        return rows.Select(ToCheckpointDto).ToArray();
    }

    public async Task<AuditCheckpointDto?> CreateCheckpointAsync(CancellationToken cancellationToken = default)
    {
        var isRelational = db.Database.IsRelational();
        var ownsTransaction = isRelational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({AuditChainAdvisoryLockId})",
                cancellationToken);
        }

        var latestEvent = await db.AuditEvents
            .AsNoTracking()
            .OrderByDescending(e => e.SequenceNumber)
            .FirstOrDefaultAsync(cancellationToken);

        if (latestEvent is null || string.IsNullOrWhiteSpace(latestEvent.EntryHashSha512))
        {
            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            return null;
        }

        var previousCheckpoint = await db.AuditCheckpoints
            .AsNoTracking()
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (previousCheckpoint is not null && previousCheckpoint.ToEventId == latestEvent.Id)
        {
            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            return ToCheckpointDto(previousCheckpoint);
        }

        var prevSeq = previousCheckpoint is not null
            ? await db.AuditEvents
                .AsNoTracking()
                .Where(e => e.Id == previousCheckpoint.ToEventId)
                .Select(e => (long?)e.SequenceNumber)
                .FirstOrDefaultAsync(cancellationToken) ?? 0L
            : 0L;

        var rangeQuery = db.AuditEvents
            .AsNoTracking()
            .Where(e => e.SequenceNumber > prevSeq && e.SequenceNumber <= latestEvent.SequenceNumber);

        var eventCount = await rangeQuery.CountAsync(cancellationToken);
        if (eventCount == 0)
        {
            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            return previousCheckpoint is not null ? ToCheckpointDto(previousCheckpoint) : null;
        }

        var fromEventId = await rangeQuery
            .OrderBy(e => e.SequenceNumber)
            .Select(e => (Guid?)e.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var payload = BuildCheckpointSigningPayload(
            fromEventId, latestEvent.Id, eventCount, latestEvent.EntryHashSha512);
        var signature = await signingKeyProvider.SignAsync(payload, cancellationToken);

        var checkpoint = new AuditCheckpoint
        {
            Id = Guid.CreateVersion7(timeProvider.GetUtcNow()),
            FromEventId = fromEventId,
            ToEventId = latestEvent.Id,
            EventCount = eventCount,
            HeadHashSha512 = latestEvent.EntryHashSha512,
            SigningKeyId = signature.KeyId,
            Algorithm = signature.Algorithm,
            SignatureBase64 = Convert.ToBase64String(signature.Signature),
            CreatedAt = timeProvider.GetUtcNow(),
        };

        db.AuditCheckpoints.Add(checkpoint);
        await db.SaveChangesAsync(cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        LogCheckpointCreated(logger, checkpoint.Id, checkpoint.EventCount, checkpoint.Algorithm,
            checkpoint.SigningKeyId);
        return ToCheckpointDto(checkpoint);
    }

    public async Task<AuditChainVerificationResult> VerifyChainAsync(CancellationToken cancellationToken = default)
    {
        var checkpoints = await db.AuditCheckpoints
            .AsNoTracking()
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var trackedEventIds = new HashSet<Guid>();
        foreach (var cp in checkpoints)
        {
            trackedEventIds.Add(cp.ToEventId);
            if (cp.FromEventId.HasValue)
                trackedEventIds.Add(cp.FromEventId.Value);
        }

        var (checkedEvents, headHash, brokenEvents, trackedEvents) =
            await StreamAndVerifyEventsAsync(trackedEventIds, cancellationToken);

        var invalidCheckpoints = await VerifyCheckpointsAsync(checkpoints, trackedEvents, cancellationToken);

        return new AuditChainVerificationResult(
            IsValid: brokenEvents.Count == 0 && invalidCheckpoints.Count == 0,
            CheckedEvents: checkedEvents,
            CheckedCheckpoints: checkpoints.Count,
            HeadHashSha512: headHash,
            BrokenEventIds: brokenEvents,
            InvalidCheckpointIds: invalidCheckpoints,
            VerifiedAt: timeProvider.GetUtcNow());
    }

    public async Task<string> ExportJsonLinesAsync(
        AuditEventQuery query,
        CancellationToken cancellationToken = default)
    {
        var rows = await BuildFilteredQuery(query)
            .OrderByDescending(e => e.SequenceNumber)
            .Take(5_000)
            .ToListAsync(cancellationToken);

        var sb = new StringBuilder(rows.Count * 256);
        foreach (var evt in rows)
            sb.AppendLine(JsonSerializer.Serialize(ToDto(evt), DetailsJsonOptions));

        return sb.ToString();
    }

    public async Task<string> ExportSyslogAsync(
        AuditEventQuery query,
        CancellationToken cancellationToken = default)
    {
        var rows = await BuildFilteredQuery(query)
            .OrderByDescending(e => e.SequenceNumber)
            .Take(5_000)
            .ToListAsync(cancellationToken);

        var sb = new StringBuilder(rows.Count * 256);
        foreach (var evt in rows)
            sb.AppendLine(FormatRfc5424Line(evt));

        return sb.ToString();
    }

    public static string ComputeEntryHashSha512(AuditEvent evt)
    {
        var ts = evt.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var canonicalDetails = CanonicalizeJson(evt.DetailsJson);

        // Length-unambiguous canonical JSON array framing prevents field delimiter collisions.
        using var ms = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(evt.SequenceNumber);
            writer.WriteStringValue(evt.Id.ToString("D"));
            writer.WriteStringValue(ts);
            writer.WriteStringValue(evt.ActorUserId?.ToString("D") ?? string.Empty);
            writer.WriteStringValue(evt.ActorName ?? string.Empty);
            writer.WriteStringValue(evt.Action);
            writer.WriteStringValue(evt.ResourceType);
            writer.WriteStringValue(evt.ResourceId);
            writer.WriteStringValue(canonicalDetails);
            writer.WriteStringValue(evt.SourceIp ?? string.Empty);
            writer.WriteStringValue(evt.PreviousHashSha512 ?? GenesisHash);
            writer.WriteEndArray();
        }

        return Convert.ToHexStringLower(SHA512.HashData(ms.GetBuffer().AsSpan(0, (int)ms.Length)));
    }

    internal static string CanonicalizeJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
                WriteCanonicalElement(writer, doc.RootElement);

            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (JsonException)
        {
            return rawJson.Trim();
        }
    }

    public static byte[] BuildCheckpointSigningPayload(
        Guid? fromEventId,
        Guid toEventId,
        int eventCount,
        string headHashSha512)
    {
        var canonical =
            $"wingkitty-audit-checkpoint:v1|{fromEventId?.ToString("D") ?? "NONE"}|{toEventId:D}|{eventCount}|{headHashSha512}";
        return Encoding.UTF8.GetBytes(canonical);
    }

    public static string FormatRfc5424Line(AuditEvent evt)
    {
        // Facility 16 (local0) * 8 + Severity 6 (Informational) = 134
        var ts = evt.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture);
        var actor = EscapeSyslogParam(evt.ActorName ?? "system");
        var resType = EscapeSyslogParam(evt.ResourceType);
        var resId = EscapeSyslogParam(evt.ResourceId);
        var ip = EscapeSyslogParam(evt.SourceIp ?? "-");
        var hash = EscapeSyslogParam(evt.EntryHashSha512 ?? string.Empty);
        var msgId = SanitizeSyslogToken(evt.Action);
        var msgTail = SanitizeSyslogMessage($"{evt.Action} {evt.ResourceType}/{evt.ResourceId}");

        return
            $"<134>1 {ts} wingkitty audit - {msgId} [wingkitty@0 seq=\"{evt.SequenceNumber}\" id=\"{evt.Id:D}\" actor=\"{actor}\" resourceType=\"{resType}\" resourceId=\"{resId}\" ip=\"{ip}\" sha512=\"{hash}\"] {msgTail}";
    }

    private async Task<(int CheckedCount, string? HeadHash, List<Guid> BrokenEvents,
            Dictionary<Guid, EventChainPosition> Tracked)>
        StreamAndVerifyEventsAsync(HashSet<Guid> trackedEventIds, CancellationToken cancellationToken)
    {
        var brokenEvents = new List<Guid>();
        var tracked = new Dictionary<Guid, EventChainPosition>(trackedEventIds.Count);
        var expectedPrev = GenesisHash;
        string? headHash = null;
        var checkedEvents = 0;
        var lastSeq = long.MinValue;
        var expectedSeq = 1L;

        while (true)
        {
            var cursor = lastSeq;
            var batch = await db.AuditEvents
                .AsNoTracking()
                .Where(e => e.SequenceNumber > cursor)
                .OrderBy(e => e.SequenceNumber)
                .Take(VerifyBatchSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
                break;

            foreach (var evt in batch)
            {
                checkedEvents++;
                lastSeq = evt.SequenceNumber;

                var recomputed = ComputeEntryHashSha512(evt);
                var seqValid = evt.SequenceNumber == expectedSeq;
                var prevMatches = string.Equals(evt.PreviousHashSha512, expectedPrev, StringComparison.Ordinal);
                var hashMatches = string.Equals(evt.EntryHashSha512, recomputed, StringComparison.Ordinal);

                if (!seqValid || !prevMatches || !hashMatches)
                    brokenEvents.Add(evt.Id);

                expectedSeq = evt.SequenceNumber + 1;
                expectedPrev = evt.EntryHashSha512 ?? recomputed;
                headHash = expectedPrev;

                if (trackedEventIds.Contains(evt.Id) && !string.IsNullOrWhiteSpace(evt.EntryHashSha512))
                    tracked[evt.Id] = new EventChainPosition(evt.SequenceNumber, evt.EntryHashSha512);
            }
        }

        return (checkedEvents, headHash, brokenEvents, tracked);
    }

    private async Task<List<Guid>> VerifyCheckpointsAsync(
        List<AuditCheckpoint> checkpoints,
        Dictionary<Guid, EventChainPosition> trackedEvents,
        CancellationToken cancellationToken)
    {
        var invalid = new List<Guid>();
        long previousToSeq = 0;

        foreach (var cp in checkpoints)
        {
            if (!await IsCheckpointValidAsync(cp, trackedEvents, previousToSeq, cancellationToken))
            {
                invalid.Add(cp.Id);
                continue;
            }

            previousToSeq = trackedEvents[cp.ToEventId].SequenceNumber;
        }

        return invalid;
    }

    private async Task<bool> IsCheckpointValidAsync(
        AuditCheckpoint cp,
        Dictionary<Guid, EventChainPosition> trackedEvents,
        long previousToSeq,
        CancellationToken cancellationToken)
    {
        if (!trackedEvents.TryGetValue(cp.ToEventId, out var toPos) ||
            !string.Equals(toPos.HashSha512, cp.HeadHashSha512, StringComparison.Ordinal))
        {
            return false;
        }

        if (toPos.SequenceNumber <= previousToSeq)
            return false;

        if (cp.FromEventId.HasValue)
        {
            if (!trackedEvents.TryGetValue(cp.FromEventId.Value, out var fromPos))
                return false;

            var expectedCount = toPos.SequenceNumber - fromPos.SequenceNumber + 1;
            if (fromPos.SequenceNumber != previousToSeq + 1 || expectedCount != cp.EventCount)
                return false;
        }
        else if (cp.EventCount != 0)
        {
            return false;
        }

        byte[] sigBytes;
        try
        {
            sigBytes = Convert.FromBase64String(cp.SignatureBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        var payload = BuildCheckpointSigningPayload(
            cp.FromEventId, cp.ToEventId, cp.EventCount, cp.HeadHashSha512);

        return await signingKeyProvider.VerifyAsync(
            payload,
            new SignatureEnvelope(cp.SigningKeyId, cp.Algorithm, sigBytes),
            allowRetiredKeys: true,
            cancellationToken: cancellationToken);
    }

    private static string? SerializeSafeDetailsJson(object? details)
    {
        if (details is null)
            return null;

        if (details is string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            try
            {
                using var _ = JsonDocument.Parse(raw);
                return raw;
            }
            catch (JsonException)
            {
                return JsonSerializer.Serialize(new { message = raw }, DetailsJsonOptions);
            }
        }

        return JsonSerializer.Serialize(details, DetailsJsonOptions);
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalElement(writer, prop.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonicalElement(writer, item);
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private IQueryable<AuditEvent> BuildFilteredQuery(AuditEventQuery query)
    {
        var q = db.AuditEvents.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            var action = query.Action.Trim();
            q = q.Where(e => e.Action.Contains(action));
        }

        if (!string.IsNullOrWhiteSpace(query.ResourceType))
        {
            var resType = query.ResourceType.Trim();
            q = q.Where(e => e.ResourceType == resType);
        }

        if (!string.IsNullOrWhiteSpace(query.Actor))
        {
            var actor = query.Actor.Trim();
            q = q.Where(e => e.ActorName != null && e.ActorName.Contains(actor));
        }

        if (query.From.HasValue)
            q = q.Where(e => e.Timestamp >= query.From.Value);

        if (query.To.HasValue)
            q = q.Where(e => e.Timestamp <= query.To.Value);

        return q;
    }

    private static string EscapeSyslogParam(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string SanitizeSyslogToken(string value)
    {
        var cleaned = new string(value.Where(c => c is >= '!' and <= '~').ToArray());
        return cleaned.Length > 0 ? cleaned : "-";
    }

    private static string SanitizeSyslogMessage(string value) =>
        value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static AuditEventDto ToDto(AuditEvent e) =>
        new(
            e.Id,
            e.Timestamp,
            e.ActorUserId,
            e.ActorName,
            e.Action,
            e.ResourceType,
            e.ResourceId,
            e.DetailsJson,
            e.SourceIp,
            e.PreviousHashSha512,
            e.EntryHashSha512);

    private static AuditCheckpointDto ToCheckpointDto(AuditCheckpoint c) =>
        new(
            c.Id,
            c.FromEventId,
            c.ToEventId,
            c.EventCount,
            c.HeadHashSha512,
            c.SigningKeyId,
            c.Algorithm,
            c.SignatureBase64,
            c.CreatedAt);

    private readonly record struct EventChainPosition(long SequenceNumber, string HashSha512);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Audit event {Action} on {ResourceType}/{ResourceId} by {Actor} from {SourceIp}")]
    private static partial void LogAuditEvent(
        ILogger logger,
        string action,
        string resourceType,
        string resourceId,
        string actor,
        string sourceIp);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Sealed audit checkpoint {CheckpointId} covering {Count} events using {Algorithm} key {KeyId}")]
    private static partial void LogCheckpointCreated(
        ILogger logger,
        Guid checkpointId,
        int count,
        string algorithm,
        string keyId);
}
