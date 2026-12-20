using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using MudMaps.Shared;

namespace MudMaps.Server.Tests;

/// <summary>
/// owner decision: no public answer names arctechonline, in its body or any header, whichever public name the request
/// came in on. The names keep answering (the host-header cases in AgentTextEndpointTests and the Connect address tests).
/// Scope (security reviews of 801dc4b and f1a18d3): the paths listed below, the skill paths and MCP tools/list, under the
/// test configuration. It checks what each answer carries, not that the answer succeeded (the served-path tests do that).
/// Not requested: /api/research/prs and /api/research/pr, whose answers are built from external repository data, and the
/// development-only /api/research/_dev/kill. Not covered either: tool-call answers, and the published app bundles,
/// which the source walk in MudMaps.Shared.Tests.PublicNameAbsenceTests covers only as source.
/// The compose settings (owner decision 2026-12-11, "Remove it": the frame header no longer names the other host) are covered by
/// <see cref="No_public_answer_names_it_under_the_compose_configuration"/>: the same requests, with the settings in
/// deploy/compose.yaml's environment block, in a Production-mode test harness. That is not the container: the harness
/// keeps its fake graphify child, fixture sites and data and its own test settings, replaces two container paths, leaves
/// out DOTNET_ variables, and varies the two switches compose does not set. It checks the repository's file, not the production host's.
/// </summary>
public class PublicNameAbsenceServerTests
{
    private const string Name = "arctechonline";

    public static TheoryData<bool, bool, bool> Switches() => new()
    {
        { true, true, true }, { true, true, false }, { true, false, true }, { true, false, false }, { false, true, true },
    };

    [Theory]
    [MemberData(nameof(Switches))]
    public async Task No_public_answer_names_it(bool research, bool http, bool skills)
    {
        await using var app = new SurfaceApp(research, http, skills);
        if (research) await app.Harness.WaitReadyAsync();
        await AssertNoAnswerNamesIt(app);
    }

    /// <summary>
    /// The environment settings of deploy/compose.yaml, read from the file so a later edit there is tested too (the
    /// reader fails on syntax it does not support, see <see cref="ParseComposeEnvironment"/>). Two values are container
    /// paths the test cannot have and are replaced (<see cref="ContainerPaths"/>); the other Maps and Usage values go in
    /// on top of the harness's test settings. Compose sets neither the public HTTP switch nor the skills switch, so all
    /// four combinations run. See the class summary for what this harness is not.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task No_public_answer_names_it_under_the_compose_configuration(bool http, bool skills)
    {
        var text = File.ReadAllText(ComposePath());
        // Belt and braces: the name is nowhere in the file, so no syntax the reader skips can carry it.
        Assert.DoesNotContain(Name, text, StringComparison.OrdinalIgnoreCase);
        // The frame origin is a host value, set in .env; a sample origin stands in for it here.
        Assert.Contains(FrameAncestorSetting, text, StringComparison.Ordinal);
        var compose = ParseComposeEnvironment(text.Replace(FrameAncestorSetting, SampleAncestor, StringComparison.Ordinal));
        Assert.Equal([SampleAncestor],
            compose.Where(kv => kv.Key.StartsWith("Maps:FrameAncestors:")).OrderBy(kv => kv.Key).Select(kv => kv.Value));
        Assert.All(ContainerPaths, k => Assert.True(compose.ContainsKey(k), $"compose no longer sets {k}"));
        var extra = compose.Where(kv => !ContainerPaths.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => (string?)kv.Value);
        Assert.Equal("true", extra["Maps:Research:Enabled"]);
        extra.Remove("Maps:Research:Enabled");

        await using var app = new SurfaceApp(research: true, http, skills, extra: extra, environment: "Production");
        await app.Harness.WaitReadyAsync();
        using (var r = await app.Client().GetAsync("/space/"))
        {
            // The compose values reached the header: proves the settings were applied, not just read.
            var csp = string.Join(" ", r.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains($"frame-ancestors 'self' {SampleAncestor};", csp);
        }
        await AssertNoAnswerNamesIt(app);
    }

    private const string FrameAncestorSetting = "${MUDMAPS_FRAME_ANCESTOR:-}";
    private const string SampleAncestor = "https://embed.example.org";

    /// <summary>Compose values that are paths inside the container; the harness supplies its own.</summary>
    private static readonly HashSet<string> ContainerPaths = ["Maps:Research:MergedGraph", "Usage:StateFile"];

    private static string ComposePath()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "MudMaps.slnx"))) root = root.Parent!;
        return Path.Combine(root.FullName, "deploy", "compose.yaml");
    }

    /// <summary>
    /// The mudmaps service's environment block as configuration keys (Maps__A__0 becomes Maps:A:0); DOTNET_ runtime
    /// variables are not configuration and are left out. Supported: one top-level <c>services:</c>, the service
    /// <c>  mudmaps:</c>, its <c>    environment:</c> mapping with <c>      KEY: value</c> lines, blank and comment lines
    /// inside it. Anything else inside the block (list form, deeper nesting, an inline comment, a repeated key), a second
    /// <c>environment:</c> anywhere, or an <c>env_file</c> fails the test instead of being skipped.
    /// </summary>
    internal static Dictionary<string, string> ParseComposeEnvironment(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        Assert.True(lines.Count(l => l.Trim() == "environment:") == 1, "compose: expected exactly one environment: block");
        Assert.False(text.Contains("env_file", StringComparison.Ordinal), "compose: env_file is not supported by this reader");
        static bool Skippable(string l) => l.Trim().Length == 0 || l.TrimStart().StartsWith('#');
        static int Indent(string l) => l.Length - l.TrimStart(' ').Length;

        int Find(int from, string exact, int indent, int parentIndent)
        {
            for (var k = from; k < lines.Length; k++)
            {
                var l = lines[k];
                if (Skippable(l)) continue;
                if (Indent(l) <= parentIndent && k > from) break;
                if (Indent(l) == indent && l.TrimEnd() == new string(' ', indent) + exact) return k;
            }
            Assert.Fail($"compose: {exact} not found at indent {indent}");
            return -1;
        }
        var services = Find(0, "services:", 0, -1);
        var service = Find(services + 1, "mudmaps:", 2, 0);
        var env = Find(service + 1, "environment:", 4, 2);

        var result = new Dictionary<string, string>();
        for (var k = env + 1; k < lines.Length; k++)
        {
            var line = lines[k];
            if (Skippable(line)) continue;
            if (Indent(line) <= 4) break;
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^ {6}([A-Za-z_][A-Za-z0-9_]*): *(.*)$");
            Assert.True(m.Success, $"compose line {k + 1}: unsupported syntax in the environment block: {line.Trim()}");
            var value = m.Groups[2].Value.Trim();
            Assert.False(value.Contains(" #", StringComparison.Ordinal), $"compose line {k + 1}: inline comment not supported");
            if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'') value = value[1..^1];
            if (m.Groups[1].Value.StartsWith("DOTNET_", StringComparison.Ordinal)) continue;
            Assert.True(result.TryAdd(m.Groups[1].Value.Replace("__", ":"), value), $"compose line {k + 1}: repeated key");
        }
        Assert.NotEmpty(result);
        return result;
    }

    private const string ComposeHead = "name: x\nservices:\n  mudmaps:\n    image: x\n    environment:\n      Maps__FrameAncestors__0: https://embed.example.org\n";

    [Fact]
    public void The_compose_reader_reads_past_blank_and_comment_lines()
    {
        // Review of 0cbfce1: a comment or blank line inside the block must not end it early.
        var env = ParseComposeEnvironment(ComposeHead + "      Usage__StateFile: /x\n\n      # a comment\n" +
            "      Maps__FrameAncestors__1: https://other.example\n      DOTNET_X: \"1\"\n    volumes: []\n");
        Assert.Equal("https://other.example", env["Maps:FrameAncestors:1"]);
        Assert.Equal("/x", env["Usage:StateFile"]);
        Assert.False(env.ContainsKey("DOTNET_X"));
    }

    [Theory]
    [InlineData("      - Maps__FrameAncestors__1=https://other.example\n")]
    [InlineData("      Maps__FrameAncestors__1: https://other.example # note\n")]
    [InlineData("      Maps__FrameAncestors__0: https://other.example\n")]
    [InlineData("        Maps__FrameAncestors__1: https://other.example\n")]
    [InlineData("    env_file: [x.env]\n")]
    [InlineData("  other:\n    environment:\n      Maps__FrameAncestors__1: https://other.example\n")]
    public void The_compose_reader_fails_on_what_it_does_not_support(string tail)
    {
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => ParseComposeEnvironment(ComposeHead + tail));
    }

    private static async Task AssertNoAnswerNamesIt(SurfaceApp app)
    {
        var paths = new List<string>
        {
            "/space/", "/city/", "/space/connect", "/city/connect", "/space/connect/mcp", "/city/connect/mcp",
            "/space/connect/components", "/city/connect/pr-review", "/space/connect?agent", "/city/connect?agent",
            "/api/v1/tools", "/api/v1/openapi.json", "/api/research/limits", "/skills/index.json",
            "/", "/apps", "/api/map", "/api/status", "/api/health", "/api/stats",
        };
        paths.AddRange(app.Surfaces.SkillPaths);
        foreach (var host in new[] { "mudmap.coderproject.org", "mudmap.arctechonline.tech", "mudmap.arctechonline.com" })
        {
            foreach (var path in paths.Distinct())
            {
                var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Host = host;
                using var r = await app.Client().SendAsync(req);
                await AssertClean(r, $"{host}{path}");
            }
            var mcp = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8),
            };
            mcp.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
            mcp.Headers.Accept.ParseAdd("application/json, text/event-stream");
            mcp.Headers.Host = host;
            using var m = await app.Client().SendAsync(mcp);
            await AssertClean(m, $"{host} POST /mcp tools/list");
        }
    }

    private static async Task AssertClean(HttpResponseMessage r, string what)
    {
        var body = Encoding.Latin1.GetString(await r.Content.ReadAsByteArrayAsync());
        Assert.False(body.Contains(Name, StringComparison.OrdinalIgnoreCase), $"{what}: body");
        foreach (var h in r.Headers.Concat(r.Content.Headers))
            foreach (var v in h.Value)
                Assert.False(v.Contains(Name, StringComparison.OrdinalIgnoreCase), $"{what}: header {h.Key}");
    }
}
