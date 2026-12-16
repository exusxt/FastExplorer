namespace FastExplorer.Core.Updates;

/// <summary>
/// Release channel: <c>stable</c> shows only releases GitHub marks as normal,
/// <c>beta</c> additionally shows pre-releases (the beta channel is a superset,
/// so a beta user is never behind a stable user).
/// </summary>
public enum UpdateChannel
{
    Stable,
    Beta,
}

public static class UpdateChannelExtensions
{
    public static string ToSettingsString(this UpdateChannel channel) =>
        channel == UpdateChannel.Beta ? "beta" : "stable";

    public static UpdateChannel FromSettingsString(string? value) =>
        string.Equals(value, "beta", StringComparison.OrdinalIgnoreCase) ? UpdateChannel.Beta : UpdateChannel.Stable;

    public static string DisplayName(this UpdateChannel channel) =>
        channel == UpdateChannel.Beta ? "Beta" : "Stable";
}

/// <summary>A downloadable file attached to a GitHub release.</summary>
public sealed record UpdateAsset(string Name, string Url, long Size);

/// <summary>One GitHub release, normalized for the updater.</summary>
public sealed class UpdateRelease
{
    public required string Version { get; init; }

    public required string TagName { get; init; }

    public required bool IsPrerelease { get; init; }

    public DateTimeOffset? PublishedAt { get; init; }

    public string? HtmlUrl { get; init; }

    public IReadOnlyList<UpdateAsset> Assets { get; init; } = [];

    /// <summary>The signed zip package this updater installs.</summary>
    public UpdateAsset? PackageAsset =>
        Assets.FirstOrDefault(a => a.Name.StartsWith("FastExplorer", StringComparison.OrdinalIgnoreCase)
            && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        ?? Assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    /// <summary>Optional SHA256SUMS.txt published next to the zip.</summary>
    public UpdateAsset? ChecksumAsset =>
        Assets.FirstOrDefault(a => a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

    private SemVer _semVer;
    private bool _semVerParsed;

    public SemVer SemVer
    {
        get
        {
            if (!_semVerParsed)
            {
                _semVerParsed = true;
                _semVer = SemVer.TryParse(Version, out var parsed) ? parsed : default;
            }

            return _semVer;
        }
    }
}

/// <summary>
/// Minimal semantic version: <c>major.minor.patch[-prerelease]</c>, a leading
/// <c>v</c> tolerated. A release outranks its own pre-releases; numeric
/// prerelease segments compare numerically ("beta.2" &lt; "beta.10").
/// </summary>
public readonly struct SemVer : IComparable<SemVer>, IEquatable<SemVer>
{
    public int Major { get; init; }
    public int Minor { get; init; }
    public int Patch { get; init; }

    /// <summary>Prerelease part without the dash; null for a normal release.</summary>
    public string? Prerelease { get; init; }

    public static bool TryParse(string? text, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        var plus = s.IndexOf('+');
        if (plus >= 0)
        {
            s = s[..plus]; // build metadata never affects precedence
        }

        var dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        var pre = dash >= 0 ? s[(dash + 1)..] : null;

        var parts = core.Split('.');
        if (parts.Length is < 1 or > 4)
        {
            return false;
        }

        Span<int> numbers = stackalloc int[3];
        for (var i = 0; i < 3; i++)
        {
            if (i < parts.Length)
            {
                if (!int.TryParse(parts[i], out numbers[i]) || numbers[i] < 0)
                {
                    return false;
                }
            }
        }

        version = new SemVer
        {
            Major = numbers[0],
            Minor = numbers[1],
            Patch = numbers[2],
            Prerelease = string.IsNullOrEmpty(pre) ? null : pre,
        };
        return true;
    }

    public int CompareTo(SemVer other)
    {
        var byCore = Major.CompareTo(other.Major);
        if (byCore != 0)
        {
            return byCore;
        }

        byCore = Minor.CompareTo(other.Minor);
        if (byCore != 0)
        {
            return byCore;
        }

        byCore = Patch.CompareTo(other.Patch);
        if (byCore != 0)
        {
            return byCore;
        }

        // No prerelease > any prerelease (1.0.0 > 1.0.0-beta.1).
        if (Prerelease is null || other.Prerelease is null)
        {
            return Prerelease is null && other.Prerelease is null
                ? 0
                : Prerelease is null ? 1 : -1;
        }

        return ComparePrerelease(Prerelease, other.Prerelease);
    }

    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var length = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < length; i++)
        {
            var a = leftParts[i];
            var b = rightParts[i];
            var aNumeric = int.TryParse(a, out var an);
            var bNumeric = int.TryParse(b, out var bn);
            var cmp = aNumeric && bNumeric
                ? an.CompareTo(bn)
                : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        // Same prefix: the shorter one has fewer identifiers -> ranks lower.
        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public bool Equals(SemVer other) => CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is SemVer other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Prerelease);

    public override string ToString() =>
        Prerelease is null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Prerelease}";
}
