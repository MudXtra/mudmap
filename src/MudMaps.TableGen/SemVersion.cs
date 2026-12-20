namespace MudMaps.Server.Components;

/// <summary>
/// A SemVer 2 version, used to match a stable NuGet version against a pin spec (<see cref="Satisfies"/>). Three or four
/// numeric parts. A version shown, put in a URL or in a file name passes <see cref="NuGetVersion.IsStable"/> first.
/// </summary>
public sealed record SemVersion(IReadOnlyList<int> Numbers, IReadOnlyList<string> Pre) : IComparable<SemVersion>
{
    public bool IsPrerelease => Pre.Count > 0;

    public static SemVersion? Parse(string? tag)
    {
        if (string.IsNullOrEmpty(tag) || tag.Length > 128) return null;
        var s = tag[0] is 'v' or 'V' ? tag[1..] : tag;
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        var core = dash < 0 ? s : s[..dash];
        var pre = dash < 0 ? [] : s[(dash + 1)..].Split('.').ToList();
        if (dash >= 0 && (pre.Count == 0 || pre.Any(p => p.Length == 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))) return null;
        var parts = core.Split('.');
        if (parts.Length is < 3 or > 4) return null;
        var nums = new List<int>();
        foreach (var p in parts)
        {
            if (p.Length is 0 or > 9 || !p.All(char.IsAsciiDigit)) return null;
            nums.Add(int.Parse(p));
        }
        while (nums.Count < 4) nums.Add(0);
        return new SemVersion(nums, pre);
    }

    public int CompareTo(SemVersion? other)
    {
        if (other is null) return 1;
        for (var i = 0; i < 4; i++)
        {
            var c = Numbers[i].CompareTo(other.Numbers[i]);
            if (c != 0) return c;
        }
        // A release ranks above its pre-releases.
        if (Pre.Count == 0 && other.Pre.Count == 0) return 0;
        if (Pre.Count == 0) return 1;
        if (other.Pre.Count == 0) return -1;
        for (var i = 0; i < Math.Min(Pre.Count, other.Pre.Count); i++)
        {
            var a = Pre[i];
            var b = other.Pre[i];
            var an = int.TryParse(a, out var ai);
            var bn = int.TryParse(b, out var bi);
            var c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.CompareOrdinal(a, b);
            if (c != 0) return c;
        }
        return Pre.Count.CompareTo(other.Pre.Count);
    }

    /// <summary>
    /// Whether this version satisfies a NuGet version spec: exact (<c>9.14.0</c>), floating (<c>9.14.*</c>, <c>8.*</c>,
    /// <c>*</c>) or a bracket range (<c>[9.0,10.0)</c>). A bare version here matches that version only; resolving a pin
    /// the way a restore does (a bare version as "at least", the lowest allowed version) is <c>NuGetRelease.PinnedAsync</c>.
    /// </summary>
    public bool Satisfies(string spec)
    {
        spec = spec.Trim();
        if (spec == "*") return !IsPrerelease;
        if (spec.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = spec[..^2].Split('.');
            if (IsPrerelease) return false;
            for (var i = 0; i < prefix.Length; i++)
            {
                if (!int.TryParse(prefix[i], out var n) || i >= 4 || Numbers[i] != n) return false;
            }
            return true;
        }
        if (spec.Length > 2 && spec[0] is '[' or '(' && spec[^1] is ']' or ')')
        {
            var inner = spec[1..^1].Split(',');
            if (inner.Length != 2) return false;
            var lo = inner[0].Trim().Length == 0 ? null : Bound(inner[0].Trim());
            var hi = inner[1].Trim().Length == 0 ? null : Bound(inner[1].Trim());
            if ((inner[0].Trim().Length > 0 && lo is null) || (inner[1].Trim().Length > 0 && hi is null)) return false;
            if (IsPrerelease) return false;
            if (lo is not null && (spec[0] == '[' ? CompareTo(lo) < 0 : CompareTo(lo) <= 0)) return false;
            if (hi is not null && (spec[^1] == ']' ? CompareTo(hi) > 0 : CompareTo(hi) >= 0)) return false;
            return true;
        }
        return Bound(spec) is { } exact && CompareTo(exact) == 0;
    }

    /// <summary>A floating spec: <c>*</c> or one ending in <c>.*</c>. A restore takes the highest version it matches.</summary>
    public static bool IsFloating(string spec)
    {
        spec = spec.Trim();
        return spec == "*" || spec.EndsWith(".*", StringComparison.Ordinal);
    }

    /// <summary>A bare version spec (<c>9.12.0</c>): neither floating nor a bracket range. NuGet reads it as "at least".</summary>
    public static bool IsBare(string spec)
    {
        spec = spec.Trim();
        return spec.Length > 0 && !IsFloating(spec) && spec[0] is not ('[' or '(');
    }

    // A version in a spec may have one to four parts: "10.0" is 10.0.0.
    private static SemVersion? Bound(string s)
    {
        var core = s.Split('-')[0];
        var parts = core.Split('.').Length;
        if (parts is >= 1 and < 3) s = core + string.Concat(Enumerable.Repeat(".0", 3 - parts)) + s[core.Length..];
        return Parse(s);
    }
}
