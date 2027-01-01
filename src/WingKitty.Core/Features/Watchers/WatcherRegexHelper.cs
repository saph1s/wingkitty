using System.Text.RegularExpressions;

namespace WingKitty.Core.Features.Watchers;

/// <summary>
/// ReDoS-safe regex compiler and evaluator for release watcher asset patterns.
/// </summary>
public static class WatcherRegexHelper
{
    public const int MaxPatternLength = 512;
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    public static Regex? Compile(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;

        var trimmed = pattern.Trim();
        if (trimmed.Length > MaxPatternLength)
            throw new ArgumentException($"Asset regex exceeds maximum allowed length of {MaxPatternLength} characters.");

        const RegexOptions baseOptions =
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

        try
        {
            return new Regex(trimmed, baseOptions | RegexOptions.NonBacktracking, MatchTimeout);
        }
        catch (NotSupportedException)
        {
            // Fall back to timeout-protected backtracking for constructs unsupported by NonBacktracking
            // (such as backreferences or lookarounds).
            try
            {
                return new Regex(trimmed, baseOptions, MatchTimeout);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Invalid asset regex pattern: {ex.Message}", ex);
            }
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid asset regex pattern: {ex.Message}", ex);
        }
    }

    public static bool IsMatch(Regex? regex, string assetName)
    {
        if (regex is null)
            return IsSupportedInstallerExtension(assetName);

        try
        {
            return regex.IsMatch(assetName);
        }
        catch (RegexMatchTimeoutException ex)
        {
            throw new ArgumentException(
                $"Asset regex timed out after {MatchTimeout.TotalMilliseconds:F0} ms (possible catastrophic backtracking).",
                ex);
        }
    }

    public static bool IsSupportedInstallerExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".msix", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".msixbundle", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".appx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".appxbundle", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".otf", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeReleaseVersion(string tagName)
    {
        var trimmed = tagName.Trim();
        if (trimmed.Length > 1 && (trimmed[0] is 'v' or 'V') && char.IsAsciiDigit(trimmed[1]))
            return trimmed[1..];

        return trimmed;
    }
}
