namespace MudMaps.Server.Components;

/// <summary>
/// The repository manifest (design 1.4): what each mapped repository ships, where its library projects are, its
/// licence and the NuGet ids it publishes (the first is the package its table follows, <see cref="ManifestEntry.NuGetId"/>; MudX and StaticInput corrected to the ids NuGet serves, merrick:02406). MudBlazor/ThemeManager and MudXtra/MudXThemeCreator are mapped but left out of
/// the component lookups (<see cref="NotLookedUp"/>): they have no component tables. These are facts about public repositories, not host values, so they live
/// in the repo; <c>ManifestTests</c> checks every path, licence and package id against the clones and fails when a
/// heuristic finds a library project the manifest does not list.
/// </summary>
public static class ComponentManifest
{
    public static readonly IReadOnlyList<ManifestEntry> Default =
    [
        new("MudBlazor/MudBlazor", RepoKind.Library, ["src/MudBlazor"], "MIT", ["MudBlazor"]) { NuGetId = "MudBlazor" },
        new("fgilde/MudBlazor.Extensions", RepoKind.Library, ["MudBlazor.Extensions"], "MIT", ["MudBlazor.Extensions"]) { NuGetId = "MudBlazor.Extensions" },
        new("CodeBeamOrg/CodeBeam.MudBlazor.Extensions", RepoKind.Library,
            ["src/CodeBeam.MudBlazor.Extensions", "src/CodeBeam.MudBlazor.Extensions.Code", "src/CodeBeam.MudBlazor.Extensions.CsvMapper", "src/CodeBeam.MudBlazor.Extensions.Qr"],
            "MIT", ["CodeBeam.MudBlazor.Extensions"])
        {
            NuGetId = "CodeBeam.MudBlazor.Extensions",
            ExtraNuGetIds = ["CodeBeam.MudBlazor.Extensions.Code", "CodeBeam.MudBlazor.Extensions.CsvMapper", "CodeBeam.MudBlazor.Extensions.Qr"],
        },
        new("MudXtra/MudX", RepoKind.Library, ["src/MudX"], "MIT", ["MudX.MudBlazor.Extension"]) { NuGetId = "MudX.MudBlazor.Extension" },
        new("MudBlazor/TryMudBlazor", RepoKind.App, [], "GPL-2.0", []),
        new("danheron/Heron.MudCalendar", RepoKind.Library, ["Heron.MudCalendar"], "MIT", ["Heron.MudCalendar"]) { NuGetId = "Heron.MudCalendar" },
        new("MudBlazor/Templates", RepoKind.App, [], "MIT", []),
        new("0phois/MudBlazor.StaticInput", RepoKind.Library, ["src"], "MIT", ["Extensions.MudBlazor.StaticInput"]) { NuGetId = "Extensions.MudBlazor.StaticInput" },
        new("CodeBeamOrg/UltimateAuth", RepoKind.Library, ["src/client/CodeBeam.UltimateAuth.Client.Blazor"], "Apache-2.0", ["CodeBeam.UltimateAuth.Client.Blazor"])
        {
            NuGetId = "CodeBeam.UltimateAuth.Client.Blazor",
        },
        new("fgilde/MudExRichTextEditor", RepoKind.Library, ["MudExRichTextEditor"], "MIT", ["MudExRichTextEditor"]) { NuGetId = "MudExRichTextEditor" },
        new("MudXtra/LottiePlayer", RepoKind.Library, ["src/Blazor.Lottie.Player"], "MIT", ["Blazor.Lottie.Player"]) { NuGetId = "Blazor.Lottie.Player" },
        new("MudBlazor/MudBlazor.Icons", RepoKind.None, [], "MIT", []),
        new("MyNihongo/MudBlazor.Markdown", RepoKind.Library, ["src/MudBlazor.Markdown"], "MIT", ["MudBlazor.Markdown"]) { NuGetId = "MudBlazor.Markdown" },
    ];

    /// <summary>Mapped repositories that are not in the component lookups (Ray, 2026-11-27).</summary>
    public static readonly IReadOnlyList<string> NotLookedUp = ["MudBlazor/ThemeManager", "MudXtra/MudXThemeCreator"];

    /// <summary>The repository that publishes <paramref name="package"/>, or null.</summary>
    public static ManifestEntry? Publisher(IEnumerable<ManifestEntry> manifest, string package) =>
        manifest.FirstOrDefault(e => e.Packages.Contains(package, StringComparer.OrdinalIgnoreCase));

    public const string CoreRepo = "MudBlazor/MudBlazor";
}
