using System.Globalization;
using System.Text;

namespace WingKitty.Protocol.Versioning;

/// <summary>
/// Faithful implementation of Windows Package Manager's <c>AppInstaller::Utility::Version</c>
/// comparison semantics (non-strict SemVer: arbitrary dot-separated segments, leading 'v',
/// numeric + trailing non-numeric suffixes, and prerelease/metadata handling).
/// </summary>
public sealed class WinGetVersion : IComparable<WinGetVersion>, IEquatable<WinGetVersion>
{
    private const string UnknownVersion = "unknown";
    private const string LatestVersion = "latest";
    private const int MaxNormalizedSortKeyLength = 256;

    private readonly VersionPart[] _parts;

    public string Raw { get; }
    public bool IsUnknown { get; }
    public bool IsLatest { get; }

    public WinGetVersion(string raw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(raw);
        Raw = raw.Trim();

        if (string.Equals(Raw, UnknownVersion, StringComparison.OrdinalIgnoreCase))
        {
            IsUnknown = true;
            _parts = [];
            return;
        }

        if (string.Equals(Raw, LatestVersion, StringComparison.OrdinalIgnoreCase))
        {
            IsLatest = true;
            _parts = [];
            return;
        }

        _parts = ParseParts(Raw);
    }

    public static bool TryParse(string? raw, out WinGetVersion? version)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            version = null;
            return false;
        }

        version = new WinGetVersion(raw);
        return true;
    }

    /// <summary>
    /// Builds a lexicographically sortable normalized key suitable for indexing in PostgreSQL
    /// while <see cref="WinGetVersionComparer"/> remains the authoritative comparator in C#.
    /// </summary>
    public string ToNormalizedSortKey()
    {
        if (IsUnknown)
            return "0:";

        if (IsLatest)
            return "9:";

        var effectiveLength = _parts.Length;
        while (effectiveLength > 0 && _parts[effectiveLength - 1].Equals(VersionPart.Zero))
            effectiveLength--;

        // Pad to at least 4 segments (Major.Minor.Build.Revision) so trailing-zero versions
        // match canonically (1.2 == 1.2.0) and sort strictly AFTER prereleases (1.2 > 1.2.0-alpha).
        var segmentCount = Math.Max(effectiveLength, 4);

        var sb = new StringBuilder(112);
        sb.Append("1:");

        for (var i = 0; i < segmentCount; i++)
        {
            if (i > 0)
                sb.Append('.');

            var part = i < effectiveLength ? _parts[i] : VersionPart.Zero;
            sb.Append(part.Integer.ToString("D20", CultureInfo.InvariantCulture));
            if (part.Other.Length > 0)
            {
                sb.Append('-');
                sb.Append(part.Other.ToLowerInvariant());
            }
            else
            {
                // Empty suffix sorts AFTER any non-empty prerelease suffix (e.g. 1.0.0 > 1.0.0-alpha)
                sb.Append('~');
            }
        }

        var key = sb.ToString();
        return key.Length <= MaxNormalizedSortKeyLength
            ? key
            : key[..MaxNormalizedSortKeyLength];
    }

    public int CompareTo(WinGetVersion? other)
    {
        if (other is null)
            return 1;

        if (ReferenceEquals(this, other))
            return 0;

        if (IsLatest != other.IsLatest)
            return IsLatest ? 1 : -1;

        if (IsUnknown != other.IsUnknown)
            return IsUnknown ? -1 : 1;

        if (IsLatest || IsUnknown)
            return 0;

        var maxLen = Math.Max(_parts.Length, other._parts.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var left = i < _parts.Length ? _parts[i] : VersionPart.Zero;
            var right = i < other._parts.Length ? other._parts[i] : VersionPart.Zero;

            var cmp = left.CompareTo(right);
            if (cmp != 0)
                return cmp;
        }

        return 0;
    }

    public bool Equals(WinGetVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is WinGetVersion other && Equals(other);

    public override int GetHashCode()
    {
        if (IsUnknown)
            return -1;

        if (IsLatest)
            return int.MaxValue;

        var hash = new HashCode();
        var effectiveLength = _parts.Length;
        while (effectiveLength > 0 && _parts[effectiveLength - 1].Equals(VersionPart.Zero))
            effectiveLength--;

        for (var i = 0; i < effectiveLength; i++)
            hash.Add(_parts[i]);

        return hash.ToHashCode();
    }

    public override string ToString() => Raw;

    public static bool operator ==(WinGetVersion? left, WinGetVersion? right) =>
        ReferenceEquals(left, right) || (left is not null && left.Equals(right));

    public static bool operator !=(WinGetVersion? left, WinGetVersion? right) => !(left == right);

    public static bool operator <(WinGetVersion? left, WinGetVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator <=(WinGetVersion? left, WinGetVersion? right) =>
        left is null || left.CompareTo(right) <= 0;

    public static bool operator >(WinGetVersion? left, WinGetVersion? right) =>
        left is not null && left.CompareTo(right) > 0;

    public static bool operator >=(WinGetVersion? left, WinGetVersion? right) =>
        left is null ? right is null : left.CompareTo(right) >= 0;

    private static VersionPart[] ParseParts(string raw)
    {
        var span = raw.AsSpan();

        var firstDigit = -1;
        for (var i = 0; i < span.Length; i++)
        {
            if (char.IsAsciiDigit(span[i]))
            {
                firstDigit = i;
                break;
            }
        }

        if (firstDigit > 0)
            span = span[firstDigit..];

        var parts = new List<VersionPart>(4);
        var start = 0;
        for (var i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '.')
            {
                var segment = span[start..i];
                parts.Add(!segment.IsEmpty ? ParsePart(segment) : VersionPart.Zero);
                start = i + 1;
            }
        }

        return parts.Count == 0 ? [VersionPart.Zero] : [.. parts];
    }

    private static VersionPart ParsePart(ReadOnlySpan<char> segment)
    {
        var digitEnd = 0;
        while (digitEnd < segment.Length && char.IsAsciiDigit(segment[digitEnd]))
            digitEnd++;

        ulong integerPart = 0;
        if (digitEnd > 0)
            _ = ulong.TryParse(segment[..digitEnd], NumberStyles.None, CultureInfo.InvariantCulture, out integerPart);

        var otherPart = digitEnd < segment.Length ? segment[digitEnd..].ToString() : string.Empty;
        return new VersionPart(integerPart, otherPart);
    }

    private readonly record struct VersionPart(ulong Integer, string Other) : IComparable<VersionPart>
    {
        public static readonly VersionPart Zero = new(0, string.Empty);

        public int CompareTo(VersionPart other)
        {
            var intCmp = Integer.CompareTo(other.Integer);
            if (intCmp != 0)
                return intCmp;

            var leftHasOther = Other.Length > 0;
            var rightHasOther = other.Other.Length > 0;

            if (leftHasOther != rightHasOther)
                return leftHasOther ? -1 : 1;

            return string.Compare(Other, other.Other, StringComparison.OrdinalIgnoreCase);
        }

        public bool Equals(VersionPart other) =>
            Integer == other.Integer &&
            string.Equals(Other, other.Other, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(Integer, StringComparer.OrdinalIgnoreCase.GetHashCode(Other));
    }
}
