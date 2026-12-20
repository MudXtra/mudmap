using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using MudMaps.AgentText;
using AgentTextFacts = MudMaps.AgentText.AgentText;

namespace MudMaps.Shared.Tests;

/// <summary>The tabbed Connect page (design 02321 section 1; security review R4b-1, R4b-2).</summary>
public sealed class ConnectPageTests : IAsyncLifetime
{
    private readonly BunitContext _ctx = new();
    private readonly Fake _http = new();

    public ConnectPageTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddMudServices();
        _ctx.Services.AddSingleton(new HttpClient(_http) { BaseAddress = new Uri("http://localhost/space/") });
        _ctx.Services.AddScoped<UsageTracker>();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ctx.DisposeAsync();

    private BunitNavigationManager Nav => (BunitNavigationManager)_ctx.Services.GetRequiredService<NavigationManager>();

    private IRenderedComponent<ConnectPage> Open(string? tab)
    {
        Nav.NavigateTo("http://localhost/space/" + (tab is null ? "connect" : "connect/" + tab));
        return _ctx.Render<ConnectPage>(p => p.Add(x => x.Tab, tab).Add(x => x.AppTitle, "The Mud system").Add(x => x.BackLabel, "Back to the star systems"));
    }

    private static string Selected(IRenderedComponent<ConnectPage> page) =>
        Assert.Single(page.FindAll("nav.mm-connect-tabs [aria-current=page]")).TextContent.Trim();

    private static string PanelTitle(IRenderedComponent<ConnectPage> page) =>
        Assert.Single(page.FindAll("h2.mm-connect-panel-title")).TextContent.Trim();

    [Theory]
    [InlineData(null, "MCP")]
    [InlineData("components", "Components")]
    [InlineData("pr-review", "PR Review")]
    [InlineData("transform", "Transform")]
    public void Each_present_tab_opens_from_its_address_with_its_own_heading(string? tab, string label)
    {
        var page = Open(tab);
        page.WaitForAssertion(() => Assert.Equal(label, Selected(page)));
        Assert.Equal(label, PanelTitle(page));
        Assert.Single(page.FindAll("h1"), h => h.TextContent.Trim() == "Connect");
        // The strip is the registry's present tabs, in order: the current one a button marked aria-current, every
        // other one a link to its own address; the panel is labelled by its heading.
        var items = page.FindAll("nav.mm-connect-tabs .mud-button-root");
        Assert.Equal(ConnectTabs.Present.Select(t => t.Label), items.Select(t => t.TextContent.Trim()));
        foreach (var (item, t) in items.Zip(ConnectTabs.Present))
        {
            if (t.Label == label) { Assert.Equal("BUTTON", item.TagName); Assert.Null(item.GetAttribute("href")); Assert.Contains("mm-nav-on", item.ClassList); }
            else { Assert.Equal("A", item.TagName); Assert.Equal(ConnectTabs.Address(t), item.GetAttribute("href")); Assert.Null(item.GetAttribute("aria-current")); }
        }
        Assert.Equal("Connect sections", page.Find("nav.mm-connect-tabs").GetAttribute("aria-label"));
        Assert.Equal("mm-connect-panel-title", page.Find("section.mm-connect-panel").GetAttribute("aria-labelledby"));
        Assert.Equal("H2", page.Find("#mm-connect-panel-title").TagName);
        // Opening an address pushes nothing and replaces nothing.
        Assert.Single(Nav.History);
    }

    [Theory]
    [InlineData("mcp")]
    [InlineData("nope")]
    [InlineData("Components")]
    [InlineData("tour")]
    public void Connect_mcp_and_an_unknown_tab_show_mcp_and_replace_the_address(string tab)
    {
        var page = Open(tab);
        Assert.Equal("MCP", Selected(page));
        // bUnit's base address is the host root; in the app it is /{app}/, so the relative address lands on /{app}/connect.
        var last = Nav.History.First();
        Assert.Equal("connect", last.Uri);
        Assert.True(last.Options.ReplaceHistoryEntry);
    }

    [Fact]
    public void Choosing_a_tab_reports_the_event_and_its_link_is_the_address()
    {
        // The navigation itself is the browser following the link (a history push), proven in page-parity's
        // tab-components-click, tab-mcp-back and tab-components-forward steps; bUnit does not follow links.
        var page = Open(null);
        var link = page.FindAll("nav.mm-connect-tabs a").Single(t => t.TextContent.Trim() == "Components");
        Assert.Equal("connect/components", link.GetAttribute("href"));
        link.Click();
        _http.WaitFor(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/track");
        Assert.Contains(_http.Bodies, b => b.Contains("\"connect_tab_components\""));
    }

    [Fact]
    public void The_title_names_the_tab_the_page_and_the_app()
    {
        Assert.Equal("Components · Connect · The Mud system", ConnectPage.Title(ConnectTabs.Present[1], "The Mud system"));
        Assert.Equal("MCP · Connect · Where Mud runs hot", ConnectPage.Title(ConnectTabs.Present[0], "Where Mud runs hot"));
    }

    [Fact]
    public void Components_shows_the_download_card_when_the_server_lists_this_version()
    {
        var release = SkillIndex.Latest("mud-component-api")!;
        _http.Answer("/skills/index.json", HttpStatusCode.OK, Encoding.UTF8.GetString(SkillPackages.IndexJson()));
        var page = Open("components");
        page.WaitForAssertion(() => Assert.Single(page.FindAll("a.mm-skill-download")));
        Assert.Equal($"../skills/{release.Name}/{release.Version}.zip", page.Find("a.mm-skill-download").GetAttribute("href"));
        Assert.Equal($"../skills/{release.Name}/SKILL.md", page.Find("a.mm-skill-md").GetAttribute("href"));
        Assert.Contains(release.Sha256, page.Find("code.mm-skill-sha").TextContent);
        Assert.Empty(page.FindAll(".mm-skill-paused"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, "{\"skills\":[{\"name\":\"mud-component-api\",\"version\":\"9.9.9\",\"sha256\":\"00\"}]}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public void Components_says_downloads_are_paused_with_no_link_when_the_server_does_not_serve_this_version(HttpStatusCode status, string body)
    {
        _http.Answer("/skills/index.json", status, body);
        var page = Open("components");
        page.WaitForAssertion(() => Assert.Contains("Downloads are paused", page.Find(".mm-skill-paused").TextContent));
        Assert.Empty(page.FindAll(".mm-skill a"));
        Assert.Empty(page.FindAll("[href*='skills/']"));
        Assert.Empty(page.FindAll("code.mm-skill-sha"));
        Assert.Empty(page.FindAll(".mm-copy-link"));
        Assert.Empty(page.FindAll(".mm-copy-button"));
    }

    [Theory]
    [InlineData("components", "mud-component-api")]
    [InlineData("pr-review", "mud-pr-review")]
    [InlineData("transform", "mud-transform")]
    public void Each_skill_tab_shows_its_absolute_skill_md_link_and_the_button_copies_only_that(string tab, string skill)
    {
        var copy = _ctx.JSInterop.SetupVoid("navigator.clipboard.writeText", _ => true);
        copy.SetVoidResult();
        _http.Answer("/skills/index.json", HttpStatusCode.OK, Encoding.UTF8.GetString(SkillPackages.IndexJson()));
        var page = Open(tab);
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".mm-copy-link")));
        // The visitor's own origin (http://localhost in the test), so either public name gives its own https link.
        var url = $"http://localhost/skills/{skill}/SKILL.md";
        Assert.Equal(url, page.Find("code.mm-copy-url").TextContent);
        Assert.Contains("Paste this link to your agent and ask it to install the skill.", page.Find(".mm-skill-share").TextContent);
        Assert.Contains("How to install it", page.Markup);
        Assert.DoesNotContain("How to add it", page.Markup);
        var button = page.Find("button.mm-copy-button");
        Assert.Equal($"Copy link to {skill}", button.GetAttribute("aria-label"));
        Assert.Equal("Copy link", button.TextContent.Trim());
        Assert.Equal("status", page.Find(".mm-copy-status").GetAttribute("role"));
        button.Click();
        var call = Assert.Single(copy.Invocations);
        Assert.Equal([url], call.Arguments);
        page.WaitForAssertion(() => Assert.Equal("Copied.", page.Find(".mm-copy-status").TextContent));
    }

    /// <summary>The link is built from the address the visitor is on: each public name, under either app, and a
    /// service mounted below a path base (whose skills are served under that base too).</summary>
    [Theory]
    [InlineData("https://mudmap.coderproject.org/", "space", "mud-component-api", "components")]
    [InlineData("https://mudmap.coderproject.org/", "city", "mud-component-api", "components")]
    [InlineData("https://mudmap.coderproject.org/", "space", "mud-pr-review", "pr-review")]
    [InlineData("https://mudmap.coderproject.org/mudmap/", "space", "mud-component-api", "components")]
    public void The_copied_link_is_the_public_address_the_visitor_is_on(string root, string app, string skill, string tab)
    {
        _ctx.Services.AddSingleton<NavigationManager>(new HostNav($"{root}{app}/", $"{root}{app}/connect/{tab}"));
        var copy = _ctx.JSInterop.SetupVoid("navigator.clipboard.writeText", _ => true);
        copy.SetVoidResult();
        _http.Answer("/skills/index.json", HttpStatusCode.OK, Encoding.UTF8.GetString(SkillPackages.IndexJson()));
        var page = _ctx.Render<ConnectPage>(p => p.Add(x => x.Tab, tab).Add(x => x.AppTitle, "The Mud system").Add(x => x.BackLabel, "Back"));
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".mm-copy-link")));
        var url = $"{root}skills/{skill}/SKILL.md";
        Assert.StartsWith("https://", url);
        Assert.Equal(url, page.Find("code.mm-copy-url").TextContent);
        page.Find("button.mm-copy-button").Click();
        Assert.Equal([url], Assert.Single(copy.Invocations).Arguments);
    }

    private sealed class HostNav : NavigationManager
    {
        public HostNav(string baseUri, string uri) => Initialize(baseUri, uri);

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }

    [Fact]
    public void A_refused_clipboard_says_so_visibly()
    {
        _ctx.JSInterop.SetupVoid("navigator.clipboard.writeText", _ => true).SetException(new Microsoft.JSInterop.JSException("NotAllowedError"));
        _http.Answer("/skills/index.json", HttpStatusCode.OK, Encoding.UTF8.GetString(SkillPackages.IndexJson()));
        var page = Open("components");
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".mm-copy-button")));
        page.Find("button.mm-copy-button").Click();
        page.WaitForAssertion(() => Assert.Contains("did not allow copying", page.Find(".mm-copy-status.mm-copy-refused").TextContent));
    }

    [Fact]
    public void Components_shows_the_release_test_and_pr_review_shows_none()
    {
        _http.Answer("/skills/index.json", HttpStatusCode.OK, Encoding.UTF8.GetString(SkillPackages.IndexJson()));
        var components = Open("components");
        components.WaitForAssertion(() => Assert.Single(components.FindAll("a.mm-skill-download")));
        var wins = WebUtility.HtmlDecode(components.Find(".mm-skill-wins").TextContent);
        Assert.Contains("Tested before release", wins);
        Assert.Contains("On 30 component questions with known answers, claude-sonnet-5-5 answered 6 correctly from memory and 29 with this skill. gpt-6-luna went from 7 to 27.", wins);
        Assert.Contains("With the skill, neither model called a real parameter wrong, and every answer named the repository and release it had checked.", wins);
        Assert.Contains("Test of 1 December 2026 on skill version 1.0.0: each question asked once per model, graded against answers taken from the libraries' source. Version 1.0.1 removes one line naming a second web address and was not tested again.", wins);
        Assert.Equal("true", components.Find(".mm-skill-wins-figures").GetAttribute("aria-hidden"));
        // owner decision: each count is its own statement with its own "of 30", both at one size; never "27 of 27", and
        // never two counts with only "to" between them.
        var figures = components.FindAll(".mm-skill-wins-figure");
        Assert.Equal(2, figures.Count);
        string[][] expected = [["claude-sonnet-5-5", "6 of 30 from memory", "29 of 30 with the skill"], ["gpt-6-luna", "7 of 30 from memory", "27 of 30 with the skill"]];
        foreach (var (figure, want) in figures.Zip(expected))
        {
            Assert.Equal(want[0], figure.QuerySelector(".mm-skill-wins-model")!.TextContent);
            Assert.Equal(want[1], figure.QuerySelector(".mm-skill-wins-count.mm-skill-wins-memory")!.TextContent);
            Assert.Equal(want[2], figure.QuerySelector(".mm-skill-wins-count.mm-skill-wins-skill")!.TextContent);
        }
        var figureText = components.Find(".mm-skill-wins-figures").TextContent;
        Assert.DoesNotContain("27 of 27", figureText);
        Assert.DoesNotContain("29 of 29", figureText);
        Assert.DoesNotMatch(@"\d+ to \d+", figureText);
        // One size: both statements take only the shared count rule; nothing styles one of them apart.
        var css = File.ReadAllText(Repo.PathOf("src", "MudMaps.Shared", "wwwroot", "mudmaps.css"));
        Assert.DoesNotContain(".mm-skill-wins-memory", css);
        Assert.DoesNotContain(".mm-skill-wins-skill", css);

        var review = Open("pr-review");
        review.WaitForAssertion(() => Assert.Single(review.FindAll("a.mm-skill-download")));
        Assert.Empty(review.FindAll(".mm-skill-wins"));
        Assert.DoesNotContain("of 30", review.Markup);

        // mud-transform has no measured test to show: its tab shows no figures either.
        var transform = Open("transform");
        transform.WaitForAssertion(() => Assert.Single(transform.FindAll("a.mm-skill-download")));
        Assert.Empty(transform.FindAll(".mm-skill-wins"));
        Assert.DoesNotContain("of 30", transform.Markup);
    }

    /// <summary>The Transform tab says what the skill does in the owner's words: it translates designs to MudBlazor and
    /// its extensions, after any design skill; never the old placeholder about moving code between Mud libraries.</summary>
    [Fact]
    public void The_transform_tab_says_it_translates_designs_to_mudblazor()
    {
        var tab = ConnectTabs.Present.Single(t => t.Slug == "transform");
        Assert.Equal("A skill for AI agents that translates designs to MudBlazor and its extensions. Use any design skill you find, then add Mud Transform.", SkillFacts.Summary(tab.Skill));
        Assert.Equal("It uses this service's component_api and list_components tools, over MCP or HTTP.", SkillFacts.Uses(tab.Skill));
        Assert.Equal("a skill that translates designs from any design skill to MudBlazor and its extensions", ConnectFacts.Blurb(tab));
        _http.Answer("/skills/index.json", HttpStatusCode.OK, Encoding.UTF8.GetString(SkillPackages.IndexJson()));
        var page = Open("transform");
        page.WaitForAssertion(() => Assert.Single(page.FindAll("a.mm-skill-download")));
        var text = WebUtility.HtmlDecode(page.Markup);
        Assert.Contains(SkillFacts.Summary(tab.Skill), text);
        Assert.Contains(SkillFacts.Uses(tab.Skill), text);
        Assert.DoesNotContain("between Mud libraries", text);
        var mcp = Open(null);
        // "The other tabs" list: the Transform link with the approved blurb beside it.
        Assert.Single(mcp.FindAll("a").Where(a => a.GetAttribute("href") == ConnectTabs.Address(tab)),
            a => WebUtility.HtmlDecode(a.ParentElement!.TextContent).Trim() == "Transform — " + ConnectFacts.Blurb(tab));
        Assert.DoesNotContain("between Mud libraries", WebUtility.HtmlDecode(mcp.Markup));
    }

    [Fact]
    public void The_mcp_tab_opens_with_the_headline_figure_and_a_link_to_the_test()
    {
        var page = Open(null);
        var line = Assert.Single(page.FindAll(".mm-connect-win"));
        Assert.Contains("claude-sonnet-5-5 answered 6 correctly from memory and 29 with the mud-component-api skill", WebUtility.HtmlDecode(line.TextContent));
        Assert.Equal("connect/components", line.QuerySelector("a")!.GetAttribute("href"));
        // It comes before everything else on the tab.
        Assert.True(page.Markup.IndexOf("mm-connect-win", StringComparison.Ordinal) < page.Markup.IndexOf("What it does", StringComparison.Ordinal));
    }

    [Fact]
    public void The_release_test_is_shown_only_for_the_tested_package()
    {
        var live = SkillIndex.Latest("mud-component-api")!;
        var test = Assert.Single(SkillTests.All);
        Assert.Same(test, SkillTests.For(live));
        Assert.Null(SkillTests.For(live with { Sha256 = new string('0', 64) }));
        Assert.Null(SkillTests.For(live with { Version = "0.0.0" }));
        Assert.Null(SkillTests.For(SkillIndex.Latest("mud-pr-review")));
        Assert.Null(SkillTests.For(SkillIndex.Latest("mud-transform")));
        Assert.Null(SkillTests.For(null));
        // W3: counts only. No rate, no percentage, no saving.
        var text = string.Join("\n", test.Lines.Append(test.Note).Append(test.Headline).Append(test.Heading));
        Assert.DoesNotContain("%", text);
        foreach (var word in new[] { "token", "faster", "cheaper", "cost", "sav", "time", "rate", "percent" })
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_tabs_and_the_agent_text_say_the_same_things()
    {
        // The full agent text against the rendered MCP and Components tabs, from the same facts (design 02321 4.1).
        _http.Answer("/skills/index.json", HttpStatusCode.OK, Encoding.UTF8.GetString(SkillPackages.IndexJson()));
        var mcp = Open(null).Markup;
        var components = Open("components");
        components.WaitForAssertion(() => Assert.Single(components.FindAll("a.mm-skill-download")));
        var review = Open("pr-review");
        review.WaitForAssertion(() => Assert.Single(review.FindAll("a.mm-skill-download")));
        var transform = Open("transform");
        transform.WaitForAssertion(() => Assert.Single(transform.FindAll("a.mm-skill-download")));
        var tabs = WebUtility.HtmlDecode(mcp + components.Markup + review.Markup + transform.Markup);
        var text = Encoding.UTF8.GetString(AgentTextFacts.Golden(AgentTextVariant.Full));

        Assert.Contains(McpFacts.PrimaryEndpoint, text);
        foreach (var endpoint in McpFacts.Endpoints) { Assert.Contains(new Uri(endpoint).GetLeftPart(UriPartial.Authority), text); Assert.Contains(endpoint, tabs); }
        foreach (var (_, path, _) in ConnectFacts.Http) { Assert.Contains(path, text); Assert.Contains(path, tabs); }
        foreach (var tool in McpFacts.Tools) { Assert.Contains(tool, text); Assert.Contains(tool, tabs); }
        // The agent text carries the eight limits a caller meets; the Connect page keeps all twelve (security review R2).
        foreach (var (label, value, source) in McpFacts.Limits)
        {
            Assert.Contains(value, tabs);
            Assert.Contains(label, tabs);
            if (AgentTextFacts.CallerLimitSources.Contains(source)) Assert.Contains($"- {label}: {value}\n", text);
            else Assert.DoesNotContain($"- {label}: ", text);
        }
        Assert.Equal(12, McpFacts.Limits.Count);
        Assert.Equal(8, AgentTextFacts.CallerLimits.Count);
        foreach (var repo in McpFacts.Repos) { Assert.Contains(repo, text); Assert.Contains(repo, tabs); }
        foreach (var r in SkillIndex.Releases)
        {
            Assert.Contains($"{r.Name} {r.Version}", text);
            Assert.Contains($"{r.Name} {r.Version}", tabs);
            Assert.Contains(r.Sha256, text);
            Assert.Contains(r.Sha256, tabs);
        }
        Assert.Contains(ConnectFacts.AgentAddress, tabs);
        Assert.Equal(AgentTextFacts.Licence, SkillFacts.Licence);
        Assert.StartsWith(AgentTextFacts.Primary, ConnectFacts.AgentAddress);
        // The reverse for endpoints: every https URL on the tabs is one of ours.
        foreach (Match m in Regex.Matches(tabs, @"https://[^\s""'<>]+"))
            Assert.True(m.Value == AgentTextFacts.Primary || m.Value.StartsWith(AgentTextFacts.Primary + "/", StringComparison.Ordinal), m.Value);
    }

    [Fact]
    public void The_tour_panel_is_a_plain_link_to_the_video_with_our_own_image()
    {
        var video = new TourVideo("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "A tour of Mud Maps", "3 minutes", "tour-thumb.webp");
        var panel = _ctx.Render<TourPanel>(p => p.Add(x => x.Video, video));
        var link = Assert.Single(panel.FindAll("a"));
        Assert.Equal(video.Url, link.GetAttribute("href"));
        Assert.Equal("_blank", link.GetAttribute("target"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Contains("(opens youtube.com)", link.TextContent);
        var img = Assert.Single(panel.FindAll("img"));
        Assert.Equal("tour-thumb.webp", img.GetAttribute("src"));
        Assert.Contains("A tour of Mud Maps", img.GetAttribute("alt"));
        Assert.Empty(panel.FindAll("iframe"));
        Assert.Contains("YouTube's own privacy terms apply there", panel.Markup);
    }

    /// <summary>An HttpClient handler that answers what a test sets and 404 otherwise, and records what was sent.</summary>
    // ---------------- "See an example" (, owner decision) ----------------

    public static TheoryData<string, string, string> Examples() => new()
    {
        { "See an example HTTP call", "Example: one HTTP call", ConnectExamples.HttpResponse },
        { "See an example of the agent text", "Example: what an agent gets", ConnectExamples.Agent },
    };

    [Theory]
    [MemberData(nameof(Examples))]
    public void Each_example_opens_a_popup_with_its_saved_sample_and_sends_no_request(string control, string title, string sample)
    {
        var dialogs = _ctx.Render<MudBlazor.MudDialogProvider>();
        var page = Open(null);
        page.WaitForAssertion(() => Assert.Equal("MCP", Selected(page)));
        var button = Assert.Single(page.FindAll("button.mm-example-open"), b => b.GetAttribute("aria-label") == control);
        Assert.Equal("See an example", button.TextContent.Trim());
        Assert.Equal("dialog", button.GetAttribute("aria-haspopup"));
        Assert.Empty(dialogs.FindAll(".mm-example"));

        var sent = _http.Bodies.Count;
        button.Click();
        dialogs.WaitForAssertion(() => Assert.Single(dialogs.FindAll(".mm-example")));
        var dialog = dialogs.Find(".mm-example");
        Assert.Equal(title, dialog.QuerySelector("h2")!.TextContent.Trim());
        Assert.Contains(dialog.QuerySelectorAll("pre.mm-example-code"), p => p.TextContent == sample);
        Assert.Contains("Opening this sends no request.", dialog.TextContent);
        // Opening the popup asked nothing of anyone: the page's own reads happened before the click.
        Assert.Equal(sent, _http.Bodies.Count);

        dialogs.Find(".mm-example-close").Click();
        dialogs.WaitForAssertion(() => Assert.Empty(dialogs.FindAll(".mm-example")));
        Assert.Equal(sent, _http.Bodies.Count);
    }

    [Fact]
    public void The_http_example_shows_the_saved_request_and_the_text_inside_the_saved_answer()
    {
        Assert.Equal("POST", ConnectExamples.HttpMethod);
        Assert.Equal("/api/v1/tools/component_api", ConnectExamples.HttpPath);
        Assert.Equal("""{"component":"MudDatePicker","member":"DateFormat"}""", ConnectExamples.HttpBody);
        using var doc = System.Text.Json.JsonDocument.Parse(ConnectExamples.HttpResponse);
        Assert.Equal("component_api", doc.RootElement.GetProperty("tool").GetString());
        Assert.False(doc.RootElement.GetProperty("isError").GetBoolean());
        Assert.Equal(doc.RootElement.GetProperty("text").GetString(), ConnectExamples.HttpResponseText);
        Assert.StartsWith("MudBlazor/MudBlazor · release ", ConnectExamples.HttpResponseText);
        Assert.Contains("MudDatePicker.DateFormat · parameter", ConnectExamples.HttpResponseText);
        // Nothing hidden: no control character but the line break and no format character.
        Assert.DoesNotContain(ConnectExamples.HttpResponseText!, c => (char.IsControl(c) && c != '\n') || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
        Assert.DoesNotContain(ConnectExamples.Agent, c => (char.IsControl(c) && c != '\n') || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    }

    [Fact]
    public void The_agent_example_is_the_committed_agent_text_the_server_serves()
    {
        Assert.Equal(AgentTextFacts.Golden(AgentTextVariant.Full), Encoding.UTF8.GetBytes(ConnectExamples.Agent));
    }

    [Fact]
    public void The_agent_example_says_how_the_text_reads_while_skill_downloads_are_paused()
    {
        var paused = Encoding.UTF8.GetString(AgentTextFacts.Golden(AgentTextVariant.NoSkills));
        Assert.Contains("\n" + ConnectExamples.AgentSkillsPausedLine + "\n", paused);
        Assert.DoesNotContain(ConnectExamples.AgentSkillsPausedLine, ConnectExamples.Agent);
        var dialogs = _ctx.Render<MudBlazor.MudDialogProvider>();
        var page = Open(null);
        page.WaitForAssertion(() => Assert.Equal("MCP", Selected(page)));
        page.FindAll("button.mm-example-open").Single(b => b.GetAttribute("aria-label") == "See an example of the agent text").Click();
        dialogs.WaitForAssertion(() => Assert.Contains("the part about skills reads only: " + ConnectExamples.AgentSkillsPausedLine, dialogs.Find(".mm-example").TextContent));
    }

    private sealed class Fake : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode, string)> _answers = new(StringComparer.Ordinal);
        private readonly List<HttpRequestMessage> _sent = [];
        public List<string> Bodies { get; } = [];

        public void Answer(string path, HttpStatusCode status, string body) => _answers[path] = (status, body);

        public void WaitFor(Func<HttpRequestMessage, bool> match)
        {
            for (var i = 0; i < 100; i++)
            {
                lock (_sent) if (_sent.Any(match)) return;
                Thread.Sleep(20);
            }
            Assert.Fail("request not sent");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (_sent) { _sent.Add(request); Bodies.Add(body); }
            return _answers.TryGetValue(request.RequestUri!.AbsolutePath, out var a)
                ? new HttpResponseMessage(a.Item1) { Content = new StringContent(a.Item2, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}

/// <summary>What the Connect page may render (security review R4b-1, R4b-2, N9).</summary>
public class ConnectCopyTests
{
    private static readonly string[] Files =
    [
        Repo.PathOf("src", "MudMaps.Shared", "ConnectPage.razor"),
        Repo.PathOf("src", "MudMaps.Shared", "McpConnect.razor"),
        Repo.PathOf("src", "MudMaps.Shared", "SkillPanel.razor"),
        Repo.PathOf("src", "MudMaps.Shared", "TourPanel.razor"),
        Repo.PathOf("src", "MudMaps.Shared", "CopyLink.razor"),
        Repo.PathOf("src", "MudMaps.Shared", "ConnectTabs.cs"),
        Repo.PathOf("src", "MudMaps.Stars", "Pages", "Connect.razor"),
        Repo.PathOf("src", "MudMaps.City", "Pages", "Connect.razor"),
    ];

    [Fact]
    public void No_connect_file_renders_raw_markup()
    {
        foreach (var f in Files)
        {
            var src = File.ReadAllText(f);
            Assert.DoesNotContain("MarkupString", src);
            Assert.DoesNotContain("AddMarkupContent", src);
            Assert.DoesNotContain("innerHTML", src, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_new_razor_copy_passes_the_scanner()
    {
        foreach (var f in Files.Where(f => f.EndsWith(".razor", StringComparison.Ordinal)))
        {
            var findings = TextScanner.Scan(File.ReadAllText(f), ScanProfile.Markup);
            Assert.True(findings.Count == 0, $"{Path.GetFileName(f)}: {string.Join("; ", findings.Select(x => $"{x.Class} {x.Detail}"))}");
        }
    }

    [Fact]
    public void The_tab_copy_held_in_code_passes_the_scanner()
    {
        var copy = new List<string>();
        copy.AddRange(ConnectFacts.Offers);
        copy.AddRange(ConnectFacts.Http.Select(h => h.Note));
        copy.AddRange(ConnectTabs.All.Select(ConnectFacts.Blurb));
        copy.AddRange(ConnectTabs.All.Select(t => SkillFacts.Summary(t.Skill)));
        copy.AddRange(ConnectTabs.All.Select(t => SkillFacts.Uses(t.Skill)));
        copy.AddRange(ConnectTabs.All.Select(t => t.Label));
        foreach (var t in SkillTests.All) { copy.Add(t.Heading); copy.AddRange(t.Lines); copy.Add(t.Note); copy.Add(t.Headline); }
        // The plain profile minus its link rule, which the HTTP paths would trip without a host: these are page copy.
        var findings = TextScanner.Scan(string.Join("\n", copy), ScanProfile.Markup);
        Assert.True(findings.Count == 0, string.Join("; ", findings.Select(x => $"{x.Class} {x.Detail}")));
    }

    [Fact]
    public void A_committed_tour_thumbnail_carries_no_metadata()
    {
        // N9: applies once ConnectFacts.Tour is set; until then no thumbnail may be committed under the name either.
        foreach (var app in new[] { "MudMaps.Stars", "MudMaps.City" })
        {
            var path = Repo.PathOf("src", app, "wwwroot", ConnectFacts.Tour?.Thumbnail ?? "tour-thumb.webp");
            if (ConnectFacts.Tour is null) { Assert.False(File.Exists(path), path); continue; }
            Assert.Empty(WebpMetadataChunks(File.ReadAllBytes(path)));
        }
        // The checker itself, on a WebP with an EXIF chunk and one without.
        Assert.Equal(["EXIF"], WebpMetadataChunks(Webp(("VP8L", 5), ("EXIF", 4))));
        Assert.Empty(WebpMetadataChunks(Webp(("VP8L", 5))));
    }

    /// <summary>The RIFF chunks of a WebP file that carry metadata: EXIF, XMP and the ICC profile.</summary>
    internal static List<string> WebpMetadataChunks(byte[] b)
    {
        Assert.True(b.Length >= 12 && Encoding.ASCII.GetString(b, 0, 4) == "RIFF" && Encoding.ASCII.GetString(b, 8, 4) == "WEBP", "not a WebP");
        var found = new List<string>();
        for (var i = 12; i + 8 <= b.Length;)
        {
            var id = Encoding.ASCII.GetString(b, i, 4);
            var size = BitConverter.ToInt32(b, i + 4);
            if (id is "EXIF" or "XMP " or "ICCP") found.Add(id.Trim());
            i += 8 + size + (size & 1);
        }
        return found;
    }

    private static byte[] Webp(params (string Id, int Size)[] chunks)
    {
        using var m = new MemoryStream();
        m.Write("RIFF"u8);
        m.Write(BitConverter.GetBytes(4 + chunks.Sum(c => 8 + c.Size + (c.Size & 1))));
        m.Write("WEBP"u8);
        foreach (var (id, size) in chunks)
        {
            m.Write(Encoding.ASCII.GetBytes(id));
            m.Write(BitConverter.GetBytes(size));
            m.Write(new byte[size + (size & 1)]);
        }
        return m.ToArray();
    }
}
