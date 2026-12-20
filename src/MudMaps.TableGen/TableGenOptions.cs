namespace MudMaps.Server.Components;

/// <summary>
/// The table generator's settings. It has no token, token file or credential field, and the generator's HTTP clients have
/// no auth handler (sentinel:02395 G4, tested): NuGet checks and archive fetches are unauthenticated. There is no clone
/// root: every table is built from the archive of the commit a release's nuspec names (Ray 2026-11-29, merrick:02406).
/// </summary>
public sealed class TableGenOptions
{
    /// <summary>Build the tables at all. Off: no parse, no NuGet check, no archive fetch (sentinel:02314 F15).</summary>
    public bool Enabled { get; set; }

    /// <summary>Ask NuGet for each library's latest stable release. Off: the release record stays as its file holds it.</summary>
    public bool NuGetChecksEnabled { get; set; } = true;

    /// <summary>Fetch release archives from codeload. Off: no table is built.</summary>
    public bool ArchiveFetchEnabled { get; set; } = true;

    public int FileTimeoutSeconds { get; set; } = 10;
    public int MaxNestingDepth { get; set; } = 256;
    public int ParseThreadStackMiB { get; set; } = 64;
    public int ArchiveTimeoutSeconds { get; set; } = 180;
}
