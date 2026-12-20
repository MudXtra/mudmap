namespace MudMaps.Server;

/// <summary>
/// Map apps this service used to host and no longer builds or serves. An old address under one of them
/// (<c>/colony</c>, <c>/islands/...</c>) is sent to the chooser at a fixed address, and the page views already counted under
/// them stay in the stats. Nothing new is counted under them: they are not sites, so no request classifies to them.
/// </summary>
public static class RetiredApps
{
    public static readonly IReadOnlySet<string> Segments = new HashSet<string>(StringComparer.Ordinal) { "colony", "islands" };

    /// <summary>Whether <paramref name="path"/> is a retired app's segment or anything under it.</summary>
    public static bool Matches(string? path)
    {
        var first = path?.Split('/', 3, StringSplitOptions.None) is [_, var segment, ..] ? segment : null;
        return first is not null && Segments.Contains(first);
    }
}
