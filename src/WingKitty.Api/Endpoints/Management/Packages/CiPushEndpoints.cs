using System.ComponentModel.DataAnnotations;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Uploads;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Yaml;

namespace WingKitty.Api.Endpoints.Management.Packages;

public sealed record CiPushCompanionFileRequest(
    [property: Required, StringLength(64, MinimumLength = 64)]
    string BlobSha256,
    [property: StringLength(256)] string? RelativePath = null);

public sealed record CiPushPackageRequest(
    [property: StringLength(64)] string? BlobSha256 = null,
    [property: StringLength(256)] string? PrimaryFileName = null,
    [property: MaxLength(64)] IReadOnlyList<CiPushCompanionFileRequest>? Transforms = null,
    [property: MaxLength(64)] IReadOnlyList<CiPushCompanionFileRequest>? CompanionFiles = null,
    [property: MaxLength(32)] IReadOnlyList<YamlFilePayload>? YamlFiles = null,
    [property: MaxLength(32)] Dictionary<int, string>? InstallerBlobBindings = null,
    [property: StringLength(128)] string? PackageIdentifier = null,
    [property: StringLength(128)] string? PackageVersion = null,
    [property: StringLength(256)] string? PackageName = null,
    [property: StringLength(256)] string? Publisher = null,
    [property: StringLength(256)] string? License = null,
    [property: StringLength(512)] string? ShortDescription = null,
    [property: StringLength(32)] string? Architecture = null,
    [property: StringLength(32)] string? InstallerType = null,
    [property: StringLength(32)] string? Scope = null,
    [property: StringLength(255)] string? ProductCode = null,
    [property: StringLength(255)] string? UpgradeCode = null,
    [property: StringLength(512)] string? SilentSwitch = null,
    [property: MaxLength(32)] string[]? Tags = null,
    bool PublishImmediately = true);

/// <summary>
/// CI/CD push endpoint (<c>POST /api/v1/feeds/{feedSlug}/push</c>) supporting both authenticated
/// user sessions and scoped <c>FeedToken</c> credentials (<c>feed:push</c>) via
/// <c>Authorization: Bearer &lt;token&gt;</c> or <c>X-WingKitty-Token</c>.
/// </summary>
public sealed class CiPushEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/feeds/{feedSlug}/push", PushAsync)
            .WithTags("CI/CD")
            .WithName("PushPackageCi")
            .RequireFeedTokenCidr()
            .Produces<PackageVersionDetailDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> PushAsync(
        string feedSlug,
        CiPushPackageRequest request,
        HttpContext httpContext,
        FeedService feedService,
        PackagePublishService publishService,
        CancellationToken ct)
    {
        if (!httpContext.User.GetUserId().HasValue &&
            string.IsNullOrWhiteSpace(EndpointAuth.TryExtractFeedToken(httpContext)))
        {
            return ApiErrorResults.Unauthorized(ctx: httpContext);
        }

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        // Authenticate at feed scope BEFORE parsing untrusted YAML or touching CAS blobs.
        var (actor, denied) = await EndpointAuth.RequireFeedPushAccessAsync(
            httpContext, feed, request.PackageIdentifier, ct);
        if (denied is not null)
            return denied;

        if (request.YamlFiles is { Count: > 0 })
            return await HandleYamlPushAsync(httpContext, feed, request, actor!, publishService, ct);

        if (string.IsNullOrWhiteSpace(request.BlobSha256))
        {
            return ApiErrorResults.BadRequest(
                "Either 'blobSha256' (uploaded via /api/v1/uploads/*) or 'yamlFiles' must be provided.",
                httpContext);
        }

        return await HandleBinaryPushAsync(httpContext, feed, request, actor!, publishService, ct);
    }

    private static async Task<IResult> HandleYamlPushAsync(
        HttpContext httpContext,
        Feed feed,
        CiPushPackageRequest request,
        FeedActionActor feedActor,
        PackagePublishService publishService,
        CancellationToken ct)
    {
        var yamlInputs = request.YamlFiles!
            .Select(f => new YamlManifestFileInput(f.FileName, f.Content))
            .ToArray();
        var parsed = WinGetYamlManifestParser.Parse(yamlInputs);

        var actor = feedActor;
        if (actor.UserId.HasValue)
        {
            var (yamlActor, yamlDenied) = await EndpointAuth.RequireFeedPushAccessAsync(
                httpContext, feed, parsed.PackageIdentifier, ct);
            if (yamlDenied is not null)
                return yamlDenied;

            actor = yamlActor!;
        }

        var bindings = request.InstallerBlobBindings is not null
            ? new Dictionary<int, string>(request.InstallerBlobBindings)
            : new Dictionary<int, string>();
        if (!string.IsNullOrWhiteSpace(request.BlobSha256) && !bindings.ContainsKey(0))
            bindings[0] = request.BlobSha256;

        var yamlCreated = await publishService.ImportParsedManifestAsync(
            feed,
            parsed,
            bindings,
            actor.UserId,
            request.PublishImmediately,
            actor.CanPublishDirectly,
            ct);

        await RecordPushSideEffectsAsync(httpContext, feed.Id, feed.Slug, yamlCreated, actor.ActorName, ct);
        return Results.Created(
            $"/api/v1/feeds/{feed.Slug}/packages/{Uri.EscapeDataString(yamlCreated.PackageIdentifier)}/versions/{Uri.EscapeDataString(yamlCreated.Version)}",
            yamlCreated);
    }

    private static async Task<IResult> HandleBinaryPushAsync(
        HttpContext httpContext,
        Feed feed,
        CiPushPackageRequest request,
        FeedActionActor initialActor,
        PackagePublishService publishService,
        CancellationToken ct)
    {
        var primaryBlobSha = request.BlobSha256!.Trim();
        var needsRepackage = request.Transforms is { Count: > 0 } || request.CompanionFiles is { Count: > 0 };
        var analysisService = httpContext.RequestServices.GetRequiredService<BlobAnalysisService>();

        // Avoid persisting extracted icon blobs before package-prefix RBAC runs when packageIdentifier is inferred.
        var needsInferredRbacCheck = string.IsNullOrWhiteSpace(request.PackageIdentifier) &&
                                     initialActor.UserId.HasValue;
        var primaryAnalysis = await analysisService.AnalyzeBlobAsync(
            primaryBlobSha,
            persistIconBlob: !needsRepackage && !needsInferredRbacCheck,
            requiredFeedId: feed.Id,
            cancellationToken: ct);

        var packageId = FirstNonEmpty(request.PackageIdentifier, primaryAnalysis.SuggestedPackageIdentifier)
                        ?? throw new ArgumentException(
                            "Could not infer PackageIdentifier from binary; supply 'packageIdentifier' explicitly.");

        // Re-check per-package RBAC and capture the narrowed CanPublishDirectly when identifier was inferred.
        var actor = initialActor;
        if (needsInferredRbacCheck)
        {
            var (pkgActor, pkgDenied) = await EndpointAuth.RequireFeedPushAccessAsync(httpContext, feed, packageId, ct);
            if (pkgDenied is not null)
                return pkgDenied;

            actor = pkgActor!;
            if (!needsRepackage)
            {
                primaryAnalysis = await analysisService.AnalyzeBlobAsync(
                    primaryBlobSha, persistIconBlob: true, requiredFeedId: feed.Id, cancellationToken: ct);
            }
        }

        var payload = await PrepareBinaryPayloadAsync(
            httpContext, feed.Id, request, primaryBlobSha, primaryAnalysis, needsRepackage, ct);

        var publishCmd = BuildPublishCommand(request, packageId, payload);

        var precomputed = new Dictionary<string, BlobAnalysisResponse>(StringComparer.Ordinal)
        {
            [payload.EffectiveBlobSha] = payload.Analysis,
        };

        var created = await publishService.PublishFromCommandAsync(
            feed,
            publishCmd,
            actor.UserId,
            actor.CanPublishDirectly,
            precomputed,
            ct);

        await RecordPushSideEffectsAsync(httpContext, feed.Id, feed.Slug, created, actor.ActorName, ct);

        return Results.Created(
            $"/api/v1/feeds/{feed.Slug}/packages/{Uri.EscapeDataString(created.PackageIdentifier)}/versions/{Uri.EscapeDataString(created.Version)}",
            created);
    }

    private static async Task<PreparedCiPayload> PrepareBinaryPayloadAsync(
        HttpContext httpContext,
        Guid feedId,
        CiPushPackageRequest request,
        string primaryBlobSha,
        BlobAnalysisResponse primaryAnalysis,
        bool needsRepackage,
        CancellationToken ct)
    {
        if (!needsRepackage)
        {
            var files = primaryAnalysis.NestedRelativePaths is { Count: > 0 }
                ? primaryAnalysis.NestedRelativePaths.Select(p => new NestedInstallerFile { RelativeFilePath = p })
                    .ToArray()
                : null;
            return new PreparedCiPayload(
                primaryBlobSha, primaryAnalysis, primaryAnalysis.NestedInstallerType, files, null, false);
        }

        var repackager = httpContext.RequestServices.GetRequiredService<MsiRepackageService>();
        var repackaged = await repackager.RepackageAsync(
            new MsiRepackageCommand(
                feedId,
                primaryBlobSha,
                request.PrimaryFileName,
                (request.Transforms ?? []).Select(t => new RepackageBlobReference(t.BlobSha256, t.RelativePath))
                .ToArray(),
                (request.CompanionFiles ?? []).Select(c => new RepackageBlobReference(c.BlobSha256, c.RelativePath))
                .ToArray()),
            ct);

        // Preserve primary MSI analysis metadata while keeping Zip Authenticode downgrade if transforms/companions exist.
        var zipAnalysis = repackaged.PrimaryMsiAnalysis ?? primaryAnalysis;
        if (zipAnalysis.Authenticode is { IsCryptographicallyValid: true } auth)
        {
            zipAnalysis = zipAnalysis with
            {
                Authenticode = new InstallerAuthenticodeRecord
                {
                    IsSigned = auth.IsSigned,
                    IsCryptographicallyValid = false,
                    Subject = auth.Subject,
                    Issuer = auth.Issuer,
                    Thumbprint = auth.Thumbprint,
                    SignatureAlgorithmOid = auth.SignatureAlgorithmOid,
                    DigestAlgorithm = auth.DigestAlgorithm,
                    IsPostQuantum = auth.IsPostQuantum,
                    NotBefore = auth.NotBefore,
                    NotAfter = auth.NotAfter,
                    IsChainTrusted = false,
                    HasCodeSigningEku = auth.HasCodeSigningEku,
                },
            };
        }

        return new PreparedCiPayload(
            repackaged.BlobSha256,
            zipAnalysis,
            repackaged.NestedInstallerType,
            [new NestedInstallerFile { RelativeFilePath = repackaged.PrimaryMsiRelativePath }],
            repackaged.RecommendedSilentSwitch,
            true);
    }

    private static PublishPackageVersionCommand BuildPublishCommand(
        CiPushPackageRequest request,
        string packageId,
        PreparedCiPayload payload)
    {
        var analysis = payload.Analysis;
        var packageVersion = FirstNonEmpty(request.PackageVersion, analysis.ProductVersion)
                             ?? throw new ArgumentException(
                                 "Could not infer PackageVersion from binary; supply 'packageVersion' explicitly.");
        var packageName = FirstNonEmpty(request.PackageName, analysis.ProductName, packageId)!;
        var publisher = FirstNonEmpty(request.Publisher, analysis.Publisher, "Unknown")!;
        var license = FirstNonEmpty(request.License, "Proprietary")!;
        var shortDesc = FirstNonEmpty(request.ShortDescription, $"{packageName} ({packageVersion})")!;
        var arch = FirstNonEmpty(request.Architecture, analysis.DetectedArchitecture, "x64")!;
        var installerType = payload.WasRepackaged && payload.NestedType is not null
            ? "zip"
            : FirstNonEmpty(request.InstallerType, analysis.DetectedInstallerType, "exe")!;
        var silent = FirstNonEmpty(request.SilentSwitch, payload.RepackagedSilentSwitch,
            analysis.SuggestedSilentSwitch);

        return new PublishPackageVersionCommand(
            PackageIdentifier: packageId,
            PackageVersion: packageVersion,
            PackageName: packageName,
            Publisher: publisher,
            License: license,
            ShortDescription: shortDesc,
            Description: null,
            PackageLocale: "en-US",
            Moniker: null,
            Channel: null,
            PackageUrl: null,
            PublisherUrl: null,
            LicenseUrl: null,
            ReleaseNotes: null,
            Tags: request.Tags,
            Installers:
            [
                new PublishInstallerInput(
                    Architecture: arch,
                    InstallerType: installerType,
                    BlobSha256: payload.EffectiveBlobSha,
                    ExternalUrl: null,
                    InstallerSha256: null,
                    Scope: FirstNonEmpty(request.Scope, "machine"),
                    InstallerLocale: null,
                    NestedInstallerType: payload.NestedType,
                    NestedInstallerFiles: payload.NestedFiles,
                    ProductCode: FirstNonEmpty(request.ProductCode, analysis.ProductCode),
                    UpgradeCode: FirstNonEmpty(request.UpgradeCode, analysis.UpgradeCode),
                    PackageFamilyName: analysis.PackageFamilyName,
                    Switches: string.IsNullOrWhiteSpace(silent) ? null : new InstallerSwitches { Silent = silent },
                    ArpEntries: null,
                    ExpectedReturnCodes: null,
                    Dependencies: null,
                    Commands: null,
                    UpgradeBehavior: null,
                    ElevationRequirement: null),
            ],
            PublishImmediately: request.PublishImmediately);
    }

    private static async Task RecordPushSideEffectsAsync(
        HttpContext httpContext,
        Guid feedId,
        string feedSlug,
        PackageVersionDetailDto created,
        string actorName,
        CancellationToken ct)
    {
        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.ci_push",
            "PackageVersion",
            $"{feedSlug}/{created.PackageIdentifier}@{created.Version}",
            new { status = created.Status.ToString() },
            actorNameOverride: actorName,
            ct: ct);

        if (created.Status is not (PackageVersionStatus.Published or PackageVersionStatus.PendingApproval))
            return;

        var eventType = created.Status == PackageVersionStatus.PendingApproval
            ? NotificationEventTypes.PackagePendingApproval
            : NotificationEventTypes.PackagePublished;

        await EndpointAuth.DispatchNotificationAsync(
            httpContext,
            eventType,
            $"{created.PackageIdentifier} {created.Version} pushed to {feedSlug}",
            $"Status: {created.Status}. Pushed by {actorName}.",
            feedId,
            new Dictionary<string, string>
            {
                ["Feed"] = feedSlug,
                ["Package"] = created.PackageIdentifier,
                ["Version"] = created.Version,
                ["Status"] = created.Status.ToString(),
                ["Actor"] = actorName,
            },
            ct);
    }

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim();

    private sealed record PreparedCiPayload(
        string EffectiveBlobSha,
        BlobAnalysisResponse Analysis,
        string? NestedType,
        IReadOnlyList<NestedInstallerFile>? NestedFiles,
        string? RepackagedSilentSwitch,
        bool WasRepackaged);
}
