namespace WingKitty.Analyzers;

public sealed record AuthenticodeTrustOptions(
    IReadOnlyList<string>? TrustedRootCertificatePaths = null,
    bool CheckCertificateRevocation = false);

public sealed record AuthenticodeSignatureInfo(
    bool IsSigned,
    bool IsCryptographicallyValid,
    string? Subject,
    string? Issuer,
    string? Thumbprint,
    string? SignatureAlgorithmOid,
    string? DigestAlgorithm,
    bool IsPostQuantum,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    bool IsChainTrusted = false,
    bool HasCodeSigningEku = false);

public sealed record BinaryAnalysisResult(
    string DetectedInstallerType,
    string? DetectedArchitecture,
    string? ProductName,
    string? Publisher,
    string? ProductVersion,
    string? ProductCode,
    string? UpgradeCode,
    string? PackageFamilyName,
    string? NestedInstallerType,
    IReadOnlyList<string>? NestedRelativePaths,
    AuthenticodeSignatureInfo? Authenticode,
    byte[]? ExtractedIconPng,
    string? SignatureSha256 = null,
    string? SuggestedSilentSwitch = null,
    IReadOnlyList<string>? Warnings = null);

public interface IBinaryAnalyzer
{
    bool CanAnalyze(string fileName);

    Task<BinaryAnalysisResult> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default);
}

public sealed record RepackageFileEntry(
    string FilePath,
    string RelativePath);

public sealed record MsiRepackageRequest(
    RepackageFileEntry PrimaryMsi,
    IReadOnlyList<RepackageFileEntry> Transforms,
    IReadOnlyList<RepackageFileEntry>? CompanionFiles = null,
    string? OutputFileName = null);

public sealed record MsiRepackageResult(
    string ZipFilePath,
    string ZipFileName,
    string Sha256,
    string Sha512,
    long SizeBytes,
    string NestedInstallerType,
    string PrimaryMsiRelativePath,
    IReadOnlyList<string> TransformRelativePaths,
    IReadOnlyList<string> IncludedRelativePaths,
    string RecommendedSilentSwitch,
    string RecommendedSilentWithProgressSwitch);
