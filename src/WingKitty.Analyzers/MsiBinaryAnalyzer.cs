using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace WingKitty.Analyzers;

/// <summary>
/// Analyzes Windows Installer (<c>.msi</c>) packages on Linux using <c>msitools</c> (<c>msiinfo</c>)
/// invoked directly via <see cref="ProcessStartInfo.ArgumentList"/> (never via a shell) with a strict timeout,
/// combined with native OLE/CFBF <c>\u0005DigitalSignature</c> Authenticode verification.
/// </summary>
public sealed class MsiBinaryAnalyzer(AuthenticodeTrustOptions? trustOptions = null) : IBinaryAnalyzer
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(15);
    private const int MaxOutputChars = 4 * 1024 * 1024;

    public bool CanAnalyze(string fileName) =>
        fileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);

    public async Task<BinaryAnalysisResult> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullPath = Path.GetFullPath(filePath);
        var warnings = new List<string>();
        Dictionary<string, string> properties = new(StringComparer.OrdinalIgnoreCase);
        string? architecture = null;

        var propertyResult = await RunMsiInfoAsync(["export", fullPath, "Property"], cancellationToken);
        if (propertyResult.BinaryMissing)
            warnings.Add("msiinfo_unavailable");
        else if (propertyResult.Succeeded)
            properties = ParsePropertyTable(propertyResult.StdOut);
        else
            warnings.Add("msiinfo_property_failed");

        if (!propertyResult.BinaryMissing)
        {
            var sumInfoResult = await RunMsiInfoAsync(["suminfo", fullPath], cancellationToken);
            if (sumInfoResult.Succeeded)
                architecture = ParseSumInfoArchitecture(sumInfoResult.StdOut);
        }

        var authenticode = AuthenticodeVerifier.VerifyMsiFile(fullPath, trustOptions);
        if (!authenticode.IsSigned)
            warnings.Add("unsigned_binary");
        else if (!authenticode.IsCryptographicallyValid)
            warnings.Add("invalid_authenticode_signature");

        properties.TryGetValue("ProductName", out var productName);
        properties.TryGetValue("Manufacturer", out var publisher);
        properties.TryGetValue("ProductVersion", out var productVersion);
        properties.TryGetValue("ProductCode", out var productCode);
        properties.TryGetValue("UpgradeCode", out var upgradeCode);

        return new BinaryAnalysisResult(
            DetectedInstallerType: "msi",
            DetectedArchitecture: architecture,
            ProductName: NullIfEmpty(productName),
            Publisher: NullIfEmpty(publisher),
            ProductVersion: NullIfEmpty(productVersion),
            ProductCode: NullIfEmpty(productCode),
            UpgradeCode: NullIfEmpty(upgradeCode),
            PackageFamilyName: null,
            NestedInstallerType: null,
            NestedRelativePaths: null,
            Authenticode: authenticode,
            ExtractedIconPng: null,
            SuggestedSilentSwitch: "/qn /norestart",
            Warnings: warnings.Count > 0 ? warnings : null);
    }

    public static Dictionary<string, string> ParsePropertyTable(string tsvOutput)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(tsvOutput))
            return result;

        var lines = tsvOutput.Split('\n');
        // Standard `msiinfo export <file> Property` emits 3 header rows (columns, types, table/key).
        var startIndex = lines.Length >= 3 &&
                         lines[0].TrimStart().StartsWith("Property\tValue", StringComparison.OrdinalIgnoreCase)
            ? 3
            : 0;

        for (var i = startIndex; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrEmpty(line))
                continue;

            var tabIndex = line.IndexOf('\t');
            if (tabIndex <= 0)
                continue;

            var key = line[..tabIndex].Trim();
            var val = line[(tabIndex + 1)..].Trim();
            if (key.Length > 0 && val.Length > 0)
                result[key] = val;
        }

        return result;
    }

    public static string? ParseSumInfoArchitecture(string sumInfoOutput)
    {
        if (string.IsNullOrWhiteSpace(sumInfoOutput))
            return null;

        var templateLine = sumInfoOutput
            .Split('\n')
            .Select(rawLine => rawLine.Trim())
            .FirstOrDefault(line => line.StartsWith("Template:", StringComparison.OrdinalIgnoreCase));

        if (templateLine is null)
            return null;

        var value = templateLine["Template:".Length..].Trim();
        var archPart = value.Split(';', 2)[0].Trim();

        if (archPart.Contains("Arm64", StringComparison.OrdinalIgnoreCase))
            return "arm64";

        if (archPart.Contains("x64", StringComparison.OrdinalIgnoreCase) ||
            archPart.Contains("AMD64", StringComparison.OrdinalIgnoreCase))
        {
            return "x64";
        }

        if (archPart.Contains("Arm", StringComparison.OrdinalIgnoreCase))
            return "arm";

        if (archPart.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            archPart.Contains("x86", StringComparison.OrdinalIgnoreCase))
        {
            return "x86";
        }

        return null;
    }

    private static async Task<MsiInfoRunResult> RunMsiInfoAsync(
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "msiinfo",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = new Process();
        process.StartInfo = psi;
        try
        {
            if (!process.Start())
                return new MsiInfoRunResult(false, false, string.Empty);
        }
        catch (Win32Exception)
        {
            return new MsiInfoRunResult(false, true, string.Empty);
        }
        catch (FileNotFoundException)
        {
            return new MsiInfoRunResult(false, true, string.Empty);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProcessTimeout);

        try
        {
            var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxOutputChars, timeoutCts.Token);
            var stderrTask = ReadBoundedAsync(process.StandardError, 64 * 1024, timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            await stderrTask;

            return new MsiInfoRunResult(process.ExitCode == 0, false, stdout);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
                throw;

            return new MsiInfoRunResult(false, false, string.Empty);
        }
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader,
        int maxChars,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read <= 0)
                break;

            var remaining = maxChars - sb.Length;
            if (remaining > 0)
                sb.Append(buffer, 0, Math.Min(read, remaining));
            // Keep draining until EOF so the child process never deadlocks on a full OS pipe buffer.
        }

        return sb.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already exited or cannot be terminated
        }
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record MsiInfoRunResult(bool Succeeded, bool BinaryMissing, string StdOut);
}
