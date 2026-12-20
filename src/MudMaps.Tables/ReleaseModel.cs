namespace MudMaps.Server.Components;

/// <summary>What the latest-release check found for one library on NuGet (Ray 2026-11-29: newest stable only).</summary>
public enum ReleaseKind
{
    /// <summary>The newest listed stable version of the library's NuGet package, and the commit its nuspec names.</summary>
    Release,
    /// <summary>No listed stable version on NuGet (or not on NuGet at all): no table.</summary>
    None,
}

/// <summary>
/// The latest release of one library: its NuGet version (<see cref="Tag"/>, a string that passed the N-6 rule) and the
/// commit its nuspec names; both null for <see cref="ReleaseKind.None"/>.
/// </summary>
public sealed record ReleaseInfo(string Repo, ReleaseKind Kind, string? Tag, string? Commit)
{
    public static ReleaseInfo NoRelease(string repo) => new(repo, ReleaseKind.None, null, null);
}
