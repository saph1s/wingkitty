namespace WingKitty.Protocol.Models;

public sealed record ManifestSearchRequest
{
    public int? MaximumResults { get; init; }
    public bool? FetchAllManifests { get; init; }
    public SearchRequestMatch? Query { get; init; }
    public IReadOnlyList<SearchRequestPackageMatchFilter>? Inclusions { get; init; }
    public IReadOnlyList<SearchRequestPackageMatchFilter>? Filters { get; init; }
}

public sealed record SearchRequestMatch
{
    public string? KeyWord { get; init; }
    public string? MatchType { get; init; }
}

public sealed record SearchRequestPackageMatchFilter
{
    public string? PackageMatchField { get; init; }
    public SearchRequestMatch? RequestMatch { get; init; }
}

public sealed record ManifestSearchResponse
{
    public required IReadOnlyList<ManifestSearchPackage> Data { get; init; }
    public string? ContinuationToken { get; init; }
    public IReadOnlyList<string>? RequiredPackageMatchFields { get; init; }
    public IReadOnlyList<string>? UnsupportedPackageMatchFields { get; init; }
}

public sealed record ManifestSearchPackage
{
    public required string PackageIdentifier { get; init; }
    public required string PackageName { get; init; }
    public required string Publisher { get; init; }
    public required IReadOnlyList<ManifestSearchVersion> Versions { get; init; }
}

public sealed record ManifestSearchVersion
{
    public required string PackageVersion { get; init; }
    public string? Channel { get; init; }
    public IReadOnlyList<string>? PackageFamilyNames { get; init; }
    public IReadOnlyList<string>? ProductCodes { get; init; }
    public IReadOnlyList<string>? AppsAndFeaturesEntryVersions { get; init; }
    public IReadOnlyList<string>? UpgradeCodes { get; init; }
}
