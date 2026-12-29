namespace WingKitty.Analyzers;

/// <summary>
/// Central dispatcher for all supported installer binary analyzers (<c>.msi</c>, <c>.msix</c>/<c>.appx</c>,
/// <c>.exe</c>, <c>.zip</c>, <c>.ttf</c>/<c>.otf</c>).
/// </summary>
public sealed class BinaryAnalyzerRegistry
{
    private readonly IReadOnlyList<IBinaryAnalyzer> _analyzers;

    public BinaryAnalyzerRegistry(AuthenticodeTrustOptions? trustOptions = null)
    {
        var msi = new MsiBinaryAnalyzer(trustOptions);
        var msix = new MsixBinaryAnalyzer(trustOptions);
        var pe = new PeBinaryAnalyzer(trustOptions);
        var zip = new ZipBinaryAnalyzer(msi, msix, pe);
        var font = new FontBinaryAnalyzer();
        _analyzers = [msi, msix, pe, zip, font];
    }

    public BinaryAnalyzerRegistry(IEnumerable<IBinaryAnalyzer> analyzers)
    {
        _analyzers = analyzers.ToArray();
    }

    public IBinaryAnalyzer? Resolve(string? fileName) =>
        string.IsNullOrWhiteSpace(fileName)
            ? null
            : _analyzers.FirstOrDefault(a => a.CanAnalyze(fileName));

    public async Task<BinaryAnalysisResult?> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        var analyzer = Resolve(originalFileName);
        if (analyzer is null)
            return null;

        return await analyzer.AnalyzeAsync(filePath, originalFileName, cancellationToken);
    }
}
