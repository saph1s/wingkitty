using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.GitOps;

public sealed record GitOpsRepositoryDto(
    Guid Id,
    Guid FeedId,
    string FeedSlug,
    string Name,
    UpstreamKind Provider,
    string RepositoryUrl,
    string Branch,
    string ManifestsPath,
    bool HasWebhookSecret,
    bool HasAccessToken,
    bool AutoPublish,
    bool Enabled,
    string? LastCommitSha,
    DateTimeOffset? LastSyncedAt,
    string? LastStatus,
    DateTimeOffset CreatedAt);

public sealed record SaveGitOpsRepositoryCommand(
    string Name,
    UpstreamKind Provider,
    string RepositoryUrl,
    string Branch,
    string ManifestsPath,
    string? WebhookSecret,
    string? AccessToken,
    bool ClearAccessToken,
    bool AutoPublish,
    bool Enabled);

public sealed record GitOpsPushPayload(
    string? Branch,
    string? CommitSha,
    IReadOnlyList<string> ChangedYamlPaths);

public sealed record GitOpsSyncResultDto(
    Guid RepositoryId,
    bool Skipped,
    string? CommitSha,
    int ImportedCount,
    int SkippedExistingCount,
    int ErrorCount,
    IReadOnlyList<string> Messages);
