using System.Text;
using MudMaps.AgentText;
using MudMaps.Shared;

namespace MudMaps.Shared.Tests;

/// <summary>
/// owner decision: the arctechonline names keep answering but are named nowhere Mud Maps serves or shows. Checked by the
/// bare string, ignoring case, so no host under either domain can come back. The server-side sweep is
/// PublicNameAbsenceServerTests; deploy configuration (deploy/) is not a public surface and is not checked here.
/// </summary>
public class PublicNameAbsenceTests
{
    public const string Name = "arctechonline";

    [Fact]
    public void No_embedded_skill_source_golden_or_index_names_it()
    {
        foreach (var resource in SkillPackages.SourceNames())
        {
            var parts = resource.Split('/', 4);
            Assert.DoesNotContain(Name, Encoding.UTF8.GetString(SkillPackages.Source(parts[1], parts[2], parts[3])), StringComparison.OrdinalIgnoreCase);
        }
        foreach (var v in AgentText.AgentText.Variants)
            Assert.DoesNotContain(Name, Encoding.UTF8.GetString(AgentText.AgentText.Golden(v)), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Name, Encoding.UTF8.GetString(SkillPackages.IndexJson()), StringComparison.OrdinalIgnoreCase);
        foreach (var p in SkillPackages.All)
            Assert.DoesNotContain(Name, Encoding.Latin1.GetString(p.Zip), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void No_published_fact_names_it()
    {
        foreach (var s in McpFacts.Endpoints.Append(McpFacts.PrimaryEndpoint).Append(McpFacts.ClaudeCli).Append(AgentText.AgentText.Primary))
            Assert.DoesNotContain(Name, s, StringComparison.OrdinalIgnoreCase);
        foreach (var t in SkillTests.All)
            Assert.DoesNotContain(Name, string.Join("\n", t.Lines.Append(t.Note).Append(t.Headline)), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Every source file the site is built from: the pages, the agent text, the tool descriptions and the skills.</summary>
    [Fact]
    public void No_file_under_src_or_skills_names_it()
    {
        var hits = new[] { "src", "skills" }
            .SelectMany(d => Directory.EnumerateFiles(Repo.PathOf(d), "*", SearchOption.AllDirectories))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" or "node_modules"))
            // TextScanner.cs holds the name as a denied host: the rule that refuses it, never shown.
            .Where(f => Path.GetFileName(f) != "TextScanner.cs")
            .Where(f => File.ReadAllText(f).Contains(Name, StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(Repo.Root, f))
            .ToList();
        Assert.Empty(hits);
    }

    [Fact]
    public void The_scanner_refuses_it_in_any_form()
    {
        foreach (var text in new[] { "https://mudmap.arctechonline.tech", "https://mudmap.arctechonline.com/mcp", "see ArcTechOnline.Tech" })
            Assert.Contains(TextScanner.Scan(text), f => f.Class == "denied-host");
    }
}
