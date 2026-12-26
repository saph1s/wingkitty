namespace WingKitty.Analyzers;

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
    DateTimeOffset? NotAfter);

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
    byte[]? ExtractedIconPng);

public interface IBinaryAnalyzer
{
    bool CanAnalyze(string fileName);

    Task<BinaryAnalysisResult> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default);
}
