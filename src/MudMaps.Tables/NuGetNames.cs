using System.Text.RegularExpressions;

namespace MudMaps.Server.Components;

/// <summary>The version rule of sentinel:02407 N-6, applied before a version is shown, put in a URL or in a file name.</summary>
public static partial class NuGetVersion
{
    [GeneratedRegex("^(0|[1-9][0-9]{0,8})(\\.(0|[1-9][0-9]{0,8})){2,3}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex StableRegex();

    /// <summary>Stable, no leading <c>v</c>, no <c>-</c> or <c>+</c>, three or four numeric parts: at most 39 characters.</summary>
    public static bool IsStable(string? v) => v is { Length: > 0 and <= 39 } && StableRegex().IsMatch(v);

    /// <summary>The numeric parts of a stable version, four of them (a missing fourth is 0).</summary>
    public static long[] Parts(string v)
    {
        var p = v.Split('.').Select(long.Parse).ToList();
        while (p.Count < 4) p.Add(0);
        return [.. p];
    }

    public static int Compare(string a, string b)
    {
        var x = Parts(a);
        var y = Parts(b);
        for (var i = 0; i < 4; i++)
        {
            var c = x[i].CompareTo(y[i]);
            if (c != 0) return c;
        }
        return string.CompareOrdinal(a, b);
    }
}

/// <summary>N-7: the shape every manifest NuGet id must have. Ids are shown as written and lowercased only for URLs.</summary>
public static partial class ManifestIds
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex IdRegex();

    public static bool IsValid(string? id) => id is { Length: > 0 and <= 100 } && IdRegex().IsMatch(id);
}
