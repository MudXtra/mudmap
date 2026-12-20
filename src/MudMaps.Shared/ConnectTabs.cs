namespace MudMaps.Shared;

public enum ConnectTabKind
{
    Mcp,
    Skill,
    Tour,
}

/// <summary>One tab of the Connect page. <see cref="Skill"/> names the skill package a skill tab shows.</summary>
public sealed record ConnectTab(string Slug, string Label, ConnectTabKind Kind, string? Skill = null);

/// <summary>The video the Tour tab links to. Null until a video and our own thumbnail are committed together.</summary>
public sealed record TourVideo(string Url, string Title, string Length, string Thumbnail);

/// <summary>Facts the Connect page shows that are not MCP facts.</summary>
public static class ConnectFacts
{
    /// <summary>The Tour tab's video. Null: the Tour tab does not exist and its address answers 404 (design 02321 section 6).</summary>
    public static readonly TourVideo? Tour = null;

    /// <summary>The address an agent is pointed at: the MCP page plus <c>?agent</c> (design 02321 section 3, the owner msg
    /// 1218). Built from the primary public name, never from the request.</summary>
    public static readonly string AgentAddress = new Uri(McpFacts.PrimaryEndpoint).GetLeftPart(UriPartial.Authority) + "/space/connect?agent";

    /// <summary>The primary public origin, for the HTTP door's lines on the MCP tab.</summary>
    public static readonly string Origin = new Uri(McpFacts.PrimaryEndpoint).GetLeftPart(UriPartial.Authority);

    /// <summary>What the service does, one line each, on the MCP tab.</summary>
    public static readonly IReadOnlyList<string> Offers =
    [
        "Component APIs of MudBlazor and " + McpFacts.RelatedComponentLibraries + " related libraries, from each one's latest stable release on NuGet",
        "A code graph: where things are declared and what connects to what",
        "Open pull requests: what they change and which parts of the code graph they touch",
    ];

    /// <summary>The HTTP door: the same tools as MCP, as plain JSON over HTTP.</summary>
    public static readonly IReadOnlyList<(string Verb, string Path, string Note)> Http =
    [
        ("GET", "/api/v1/tools", "the tools, each with a JSON Schema for its arguments"),
        ("POST", "/api/v1/tools/{name}", "call one; the body is the arguments as a JSON object"),
        ("GET", "/api/v1/openapi.json", "the same as OpenAPI 3.1"),
    ];

    /// <summary>One line on each tab, for the MCP tab's list of the other tabs.</summary>
    public static string Blurb(ConnectTab tab) => tab.Slug switch
    {
        "components" => "a skill that checks Mud component APIs before code is written or reviewed",
        "pr-review" => "a skill for reviewing Mud pull requests against the component APIs",
        "transform" => "a skill that translates designs from any design skill to MudBlazor and its extensions",
        "tour" => "a video of the map pages, on YouTube",
        _ => "",
    };

    /// <summary>The only form a Tour URL may take; a test checks <see cref="Tour"/> against it.</summary>
    public const string TourUrlPattern = @"^https://www\.youtube\.com/watch\?v=[A-Za-z0-9_-]{11}$";
}

/// <summary>
/// The Connect page's tabs, read by the client (the tab strip) and by the server (the direct-open allow-list), so the
/// two cannot drift (design 02321 section 1.1). The MCP tab is always present and its address is the bare
/// <c>connect</c>; a skill tab is present when its skill is in <see cref="SkillIndex"/>, and the Tour tab when
/// <see cref="ConnectFacts.Tour"/> is set.
/// </summary>
public static class ConnectTabs
{
    /// <summary>the owner's open question (a): false shows a skill tab only once its skill ships.</summary>
    public const bool ShowUnshippedSkillTabs = false;

    public const string McpSlug = "mcp";

    /// <summary>Every tab the page can ever have, in order. Counter keys and event names come from this list.</summary>
    public static readonly IReadOnlyList<ConnectTab> All =
    [
        new(McpSlug, "MCP", ConnectTabKind.Mcp),
        new("components", "Components", ConnectTabKind.Skill, "mud-component-api"),
        new("pr-review", "PR Review", ConnectTabKind.Skill, "mud-pr-review"),
        new("transform", "Transform", ConnectTabKind.Skill, "mud-transform"),
        new("tour", "Tour", ConnectTabKind.Tour),
    ];

    /// <summary>The tabs that exist in this build.</summary>
    public static IReadOnlyList<ConnectTab> Present { get; } = All.Where(IsPresent).ToList();

    /// <summary>The slugs a direct-open address may name, lower case, compared ordinally.</summary>
    public static IReadOnlyList<string> PresentSlugs { get; } = Present.Select(t => t.Slug).ToList();

    private static bool IsPresent(ConnectTab tab) => tab.Kind switch
    {
        ConnectTabKind.Mcp => true,
        ConnectTabKind.Skill => SkillIndex.Has(tab.Skill!) || ShowUnshippedSkillTabs,
        ConnectTabKind.Tour => ConnectFacts.Tour is not null,
        _ => false,
    };

    /// <summary>A tab's canonical address relative to the app: <c>connect</c> for MCP, <c>connect/{slug}</c> otherwise.</summary>
    public static string Address(ConnectTab tab) => tab.Kind == ConnectTabKind.Mcp ? "connect" : "connect/" + tab.Slug;
}

/// <summary>Our own words for each skill tab. The facts on the download card come from <see cref="SkillIndex"/>.</summary>
public static class SkillFacts
{
    /// <summary>The licence of the skill packages and the agent text (Q-B; security review R4-4 i). The agent text's
    /// own constant must equal it; a test holds the two together.</summary>
    public const string Licence = "MIT";

    public static string Summary(string? skill) => skill switch
    {
        "mud-component-api" => "A skill for AI agents that checks MudBlazor and Mud-family component APIs (parameters, events, defaults and methods) before code is written, ported or reviewed.",
        "mud-pr-review" => "A skill for AI agents that reviews Mud pull requests against the component APIs.",
        "mud-transform" => "A skill for AI agents that translates designs to MudBlazor and its extensions. Use any design skill you find, then add Mud Transform.",
        _ => "",
    };

    public static string Uses(string? skill) => skill switch
    {
        "mud-component-api" => "It uses this service's component_api and list_components tools, over MCP or HTTP.",
        "mud-transform" => "It uses this service's component_api and list_components tools, over MCP or HTTP.",
        _ => "",
    };
}

/// <summary>A skill package's test before release, as it is shown on the Connect page. <see cref="Sha256"/> is the
/// checksum of the exact zip that was tested, so the text is never shown for any other package.</summary>
public sealed record SkillTest(string Skill, string Version, string Sha256, string Heading, IReadOnlyList<SkillTestFigure> Figures, IReadOnlyList<string> Lines, string Note, string Headline);

/// <summary>One model's counts, shown large: right from memory, then right with the skill, of <see cref="Of"/>.</summary>
public sealed record SkillTestFigure(string Model, int Before, int After, int Of);

/// <summary>
/// The measured results the Connect page shows (owner decision; figures from the M2 test of 2026-12-01,
/// <c>artifacts/m2/summary.json</c>, arms a and c). Only counts from that test: no rate, no saving
/// and no figure for any other skill or version.
/// </summary>
public static class SkillTests
{
    public static readonly IReadOnlyList<SkillTest> All =
    [
        new("mud-component-api", "1.0.1", "8a8da90e494b3b5ace31120e7b1b96dec93fefb7688e0ee64886ac04204ccd81",
            "Tested before release",
            [new("claude-sonnet-5-5", 6, 29, 30), new("gpt-6-luna", 7, 27, 30)],
            [
                "On 30 component questions with known answers, claude-sonnet-5-5 answered 6 correctly from memory and 29 with this skill. gpt-6-luna went from 7 to 27.",
                "With the skill, neither model called a real parameter wrong, and every answer named the repository and release it had checked.",
            ],
            "Test of 1 December 2026 on skill version 1.0.0: each question asked once per model, graded against answers taken from the libraries' source. Version 1.0.1 removes one line naming a second web address and was not tested again.",
            "Tested before release: on 30 component questions, claude-sonnet-5-5 answered 6 correctly from memory and 29 with the mud-component-api skill."),
    ];

    /// <summary>The test of exactly this package (name, version and checksum), or null.</summary>
    public static SkillTest? For(SkillRelease? release) =>
        release is null ? null : All.FirstOrDefault(t => t.Skill == release.Name && t.Version == release.Version && t.Sha256 == release.Sha256);
}
