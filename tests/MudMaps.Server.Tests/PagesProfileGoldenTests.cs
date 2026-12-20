using System.Text;
using System.Text.Json.Nodes;
using MudMaps.Server.Research;

namespace MudMaps.Server.Tests;

/// <summary>
/// The pages' door (<c>POST /api/research</c>) must keep exactly the catalog it had at a674ecc: the same
/// <c>tools/list</c> bytes and the same validator verdict for every case in golden/validator-cases.jsonl. The golden
/// files were written by a674ecc's own code (MUDMAPS_CAPTURE_GOLDEN set), before any change. They were regenerated once,
/// for the repository list swap : the only change is the repository list in the enums and the verdicts,
/// MyNihongo/MudBlazor.Markdown in the place of MudXtra/MudXtra.CodeAnalysis. Never regenerate them for anything else.
/// </summary>
public class PagesProfileGoldenTests
{
    private static readonly string Golden = Path.Combine(AppContext.BaseDirectory, "golden");

    /// <summary>The 15 configured repositories, as the service uses them by default.</summary>
    private static string[] Repos => new MapsOptions().Repos.Select(r => r.FullName).ToArray();

    private static ToolCatalog Pages() => new(Repos);

    private static string Verdicts(ToolCatalog catalog)
    {
        var sb = new StringBuilder();
        foreach (var line in File.ReadAllLines(Path.Combine(Golden, "validator-cases.jsonl")))
        {
            var c = JsonNode.Parse(line)!.AsObject();
            var verdict = catalog.Validate(c["tool"]!.GetValue<string>(), c["arguments"]!.AsObject());
            sb.Append(line).Append('\t').Append(verdict ?? "<valid>").Append('\n');
        }
        return sb.ToString();
    }

    [Fact]
    public void Pages_tools_list_is_byte_identical_to_a674ecc_with_the_list_swap()
    {
        if (Environment.GetEnvironmentVariable("MUDMAPS_CAPTURE_GOLDEN") is { Length: > 0 } dir)
            File.WriteAllText(Path.Combine(dir, "pages-tools-list.golden.json"), Pages().ToolsListJson);
        Assert.Equal(File.ReadAllText(Path.Combine(Golden, "pages-tools-list.golden.json")), Pages().ToolsListJson);
    }

    [Fact]
    public void Pages_validator_verdicts_are_identical_to_a674ecc_with_the_list_swap()
    {
        if (Environment.GetEnvironmentVariable("MUDMAPS_CAPTURE_GOLDEN") is { Length: > 0 } dir)
            File.WriteAllText(Path.Combine(dir, "pages-validator.golden.txt"), Verdicts(Pages()));
        Assert.Equal(File.ReadAllText(Path.Combine(Golden, "pages-validator.golden.txt")), Verdicts(Pages()));
    }
}
