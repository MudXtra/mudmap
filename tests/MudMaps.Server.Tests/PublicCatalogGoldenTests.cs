using System.Text.Json.Nodes;
using MudMaps.AgentText;
using MudMaps.Server.Research;

namespace MudMaps.Server.Tests;

/// <summary>
/// security review C1: the public catalog's agent-facing text is pinned and scanned. <c>tools/list</c> on the public
/// profile and <c>openapi.json</c> at a fixed base are compared byte for byte with golden files, and every
/// <c>description</c> string in both, graphify's own tool descriptions included, passes the shared scanner. A graphify
/// upgrade that rewrites <c>graphify-tools.json</c> therefore fails here until the new text is reviewed. The goldens
/// are written only with MUDMAPS_CAPTURE_GOLDEN set, and every change to them goes back to security review.
/// </summary>
public class PublicCatalogGoldenTests
{
    private static readonly string Golden = Path.Combine(AppContext.BaseDirectory, "golden");

    private static string[] Repos => new MapsOptions().Repos.Select(r => r.FullName).ToArray();

    private static ToolCatalog Public() => new(Repos, CatalogProfile.Public);

    /// <summary>The fixed base the openapi golden is written for: the first public origin.</summary>
    private static string Base => OpenApiDocument.NormalizeBase(MudMaps.AgentText.AgentText.Primary);

    /// <summary>The openapi.json bytes as <c>Program.cs</c> serves them, for <see cref="Base"/>.</summary>
    private static string OpenApi() => System.Text.Encoding.UTF8.GetString(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
        OpenApiDocument.Build(Public(), Base, ResearchGateway.BuildInstructions(Repos), ResearchGateway.ServerVersion)));

    private static void Matches(string file, string actual)
    {
        if (Environment.GetEnvironmentVariable("MUDMAPS_CAPTURE_GOLDEN") is { Length: > 0 } dir)
            File.WriteAllText(Path.Combine(dir, file), actual);
        Assert.Equal(File.ReadAllText(Path.Combine(Golden, file)), actual);
    }

    [Fact]
    public void Public_tools_list_matches_its_golden() => Matches("public-tools-list.golden.json", Public().ToolsListJson);

    [Fact]
    public void Openapi_at_the_fixed_base_matches_its_golden()
    {
        Assert.Equal(MudMaps.AgentText.AgentText.Primary, Base);
        Matches("public-openapi.golden.json", OpenApi());
    }

    /// <summary>Every string under a <c>description</c> key, with the JSON path it was found at.</summary>
    internal static IEnumerable<(string Path, string Text)> Descriptions(JsonNode? node, string path = "$")
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    if (key == "description" && child is JsonValue v && v.TryGetValue<string>(out var text)) yield return ($"{path}.{key}", text);
                    else foreach (var d in Descriptions(child, $"{path}.{key}")) yield return d;
                }
                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                    foreach (var d in Descriptions(arr[i], $"{path}[{i}]")) yield return d;
                break;
        }
    }

    public static TheoryData<string> Surfaces() => new() { "tools/list", "openapi.json" };

    [Theory]
    [MemberData(nameof(Surfaces))]
    public void Every_description_passes_the_shared_scanner(string surface)
    {
        var doc = JsonNode.Parse(surface == "tools/list" ? Public().ToolsListJson : OpenApi());
        var all = Descriptions(doc).ToList();
        // Every tool and every one of its properties has its description scanned (eight tools on the public profile).
        Assert.True(all.Count >= 8 + 8, $"{all.Count} descriptions");
        var findings = all.SelectMany(d => TextScanner.Scan(d.Text).Select(f => $"{d.Path}: {f.Class} {f.Detail}")).ToList();
        Assert.True(findings.Count == 0, string.Join("\n", findings));
    }
}
