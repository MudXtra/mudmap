using System.Security.Cryptography;
using System.Text;
using MudMaps.AgentText;
using MudMaps.Shared;

namespace MudMaps.Shared.Tests;

/// <summary>
/// Every published skill file, pinned by sha256. A published version's bytes never change: an edit to any file here
/// fails until it comes as a new version folder with its own rows. The mud-pr-review 1.1.0 rows are revision 10 of the
/// text exactly as the owner approved it (2026-12-11); the mud-transform 1.0.0 SKILL.md row is revision 5 of its text
/// (owner decision 2026-12-17). See skills/README.md for adding a version.
/// </summary>
public class SkillSourceHashTests
{
    public static readonly IReadOnlyDictionary<string, string> Pinned = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["skills/mud-component-api/1.0.1/SKILL.md"] = "5287faa9e41d893be3e5d4c59de9451f799e03d568bd113f54822157f795d0de",
        ["skills/mud-component-api/1.0.1/agents/openai.yaml"] = "ffaf5f07e4b556f35d09960151de44dfc9d6d04b676cafbdbe6dca23aba0ac6f",
        ["skills/mud-pr-review/1.1.0/SKILL.md"] = "37ad0675e2526684fb5cfbd96e28d083f937ff12f32acf86de0ffa88382db997",
        ["skills/mud-pr-review/1.1.0/agents/openai.yaml"] = "c21cfe1e3bcd16de1098edc5d14e84703b91f3c84ef68b6850df7f020764d04e",
        ["skills/mud-pr-review/1.1.0/references/AI_REVIEW.md"] = "0d9c2011da2520319f706e5567f880f68a767314b6d9ccceb30fc690b7609d0d",
        ["skills/mud-pr-review/1.1.0/references/MUD-FAMILY.md"] = "24b5cf02428008d636ee29623affb8abcd118c3d5745f861b5854991d70b3d2a",
        ["skills/mud-transform/1.0.0/SKILL.md"] = "f0f46b4004e25a0dc8778a0f69a2b8caa18f6ce90cf8ff9a05402f1b4c08fe53",
        ["skills/mud-transform/1.0.0/agents/openai.yaml"] = "574081bab818d1bbba42a1411adc550d7098bf175973908555c63ba2afca8228",
    };

    [Fact]
    public void The_embedded_skill_sources_are_exactly_the_pinned_files() =>
        Assert.Equal(Pinned.Keys.Order(StringComparer.Ordinal), SkillPackages.SourceNames());

    [Fact]
    public void Every_skill_source_has_its_pinned_sha256()
    {
        foreach (var (resource, sha) in Pinned)
        {
            var parts = resource.Split('/', 4); // skills/{name}/{version}/{file}
            Assert.True(sha == Convert.ToHexStringLower(SHA256.HashData(SkillPackages.Source(parts[1], parts[2], parts[3]))), resource);
        }
    }

    [Fact]
    public void Exactly_the_pinned_versions_are_published() =>
        Assert.Equal(Pinned.Keys.Select(k => string.Join('/', k.Split('/').Skip(1).Take(2))).Distinct().Order(StringComparer.Ordinal),
            SkillIndex.Releases.Select(r => $"{r.Name}/{r.Version}").Order(StringComparer.Ordinal));

    /// <summary>The index description of mud-pr-review is its SKILL.md front matter's description line. mud-transform's is
    /// not: its index description is the public wording the owner gave, as mud-component-api's is its own.</summary>
    [Fact]
    public void The_pr_review_description_is_its_front_matter_line()
    {
        var release = SkillIndex.Latest("mud-pr-review")!;
        var md = Encoding.UTF8.GetString(SkillPackages.Source(release.Name, release.Version, "SKILL.md"));
        var line = md.Split('\n').Single(l => l.StartsWith("description: ", StringComparison.Ordinal));
        Assert.Equal(line["description: ".Length..], release.Description);
    }
}
