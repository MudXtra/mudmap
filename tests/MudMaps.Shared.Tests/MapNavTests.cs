using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace MudMaps.Shared.Tests;

/// <summary>The hero's app switch: a Space | City button group, the current app selected and the other
/// a link to it; no menu, and no link to any other app.</summary>
// MudBlazor's services are async-disposable only, so the context is disposed with DisposeAsync, not by xUnit's Dispose.
public sealed class MapNavTests : IAsyncLifetime
{
    private readonly BunitContext _ctx = new();
    private const string Switch = ".mm-nav-switch";

    public MapNavTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddMudServices();
        _ctx.Services.AddSingleton(new HttpClient { BaseAddress = new Uri("http://localhost/space/") });
        _ctx.Services.AddScoped<UsageTracker>();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ctx.DisposeAsync();

    private IRenderedComponent<MapNav> Render(string current, string page)
    {
        _ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"http://localhost/{page}/");
        return _ctx.Render<MapNav>(p => p.Add(x => x.Current, current));
    }

    [Theory]
    [InlineData("space", "Space", "City", "http://localhost/city/")]
    [InlineData("city", "City", "Space", "http://localhost/space/")]
    public void The_current_app_is_selected_and_the_other_is_a_link_to_it(string current, string label, string other, string href)
    {
        var nav = Render(current, current);
        var segments = nav.FindAll($"{Switch} > *");
        Assert.Equal(["Space", "City"], segments.Select(s => s.TextContent.Trim()));

        var selected = Assert.Single(nav.FindAll($"{Switch} [aria-current='page']"));
        Assert.Equal(label, selected.TextContent.Trim());
        Assert.Equal("BUTTON", selected.TagName);
        Assert.Contains("mm-nav-on", selected.ClassList);
        Assert.Null(selected.GetAttribute("href"));

        var link = Assert.Single(nav.FindAll($"{Switch} a"));
        Assert.Equal(other, link.TextContent.Trim());
        Assert.Equal(href, link.GetAttribute("href"));
        Assert.Null(link.GetAttribute("aria-current"));
        Assert.DoesNotContain("mm-nav-on", link.ClassList);
    }

    [Theory]
    [InlineData("space")]
    [InlineData("city")]
    public void There_is_no_menu_arrow_and_the_switch_links_only_to_space_or_city(string current)
    {
        var nav = Render(current, current);
        Assert.Empty(nav.FindAll(".mud-menu"));
        Assert.Empty(nav.FindAll($"{Switch} svg"));
        Assert.All(nav.FindAll($"{Switch} a"), a =>
            Assert.Contains(a.GetAttribute("href"), new[] { "http://localhost/space/", "http://localhost/city/" }));
    }

    [Fact]
    public void The_MCP_link_is_built_like_the_switch_so_it_is_the_same_size()
    {
        // The MCP link matches the switch. Same group variant and size classes and the same button classes
        // as the switch's link, so MudBlazor gives both the same height, padding and type size.
        var nav = Render("space", "space");
        var mcpGroup = nav.Find(".mm-nav-mcp");
        var switchGroup = nav.Find(Switch);
        Assert.Equal(GroupLook(switchGroup.ClassList), GroupLook(mcpGroup.ClassList));

        var mcp = Assert.Single(mcpGroup.QuerySelectorAll("a"));
        Assert.Equal("MCP", mcp.TextContent.Trim());
        Assert.Equal("connect", mcp.GetAttribute("href"));
        Assert.Equal("Connect to Mud Maps over MCP", mcp.GetAttribute("aria-label"));
        Assert.Equal(nav.Find($"{Switch} a").ClassList.OrderBy(c => c), mcp.ClassList.OrderBy(c => c));
        Assert.Empty(nav.FindAll(".mud-chip"));

        static IEnumerable<string> GroupLook(IEnumerable<string> classes) =>
            classes.Where(c => c.StartsWith("mud-button-group-", StringComparison.Ordinal)).Order();
    }

    [Theory]
    [InlineData("space")]
    [InlineData("city")]
    public void A_GitHub_link_to_the_source_repository_sits_beside_the_switch(string current)
    {
        var nav = Render(current, current);
        var children = nav.Find(".mm-nav").Children.Select(c => c.ClassList).ToList();
        Assert.Contains("mm-nav-source", children[^1]);
        Assert.Contains("mm-nav-switch", children[^2]);

        var gh = nav.Find(".mm-nav-source a");
        Assert.Equal("https://github.com/MudXtra/mudmap", gh.GetAttribute("href"));
        Assert.Equal("GitHub", gh.TextContent.Trim());
        Assert.Contains("GitHub", gh.GetAttribute("aria-label"));
        Assert.Contains("mud-button-group-outlined", nav.Find(".mm-nav-source").ClassList);
        Assert.NotNull(gh.QuerySelector("svg"));
        Assert.Null(gh.GetAttribute("target"));
        Assert.Empty(nav.FindAll($"{Switch} .mm-nav-source"));
        // Built like the MCP link: same group look and same button classes, so the same height.
        Assert.Equal(nav.Find(".mm-nav-mcp").ClassList.Where(c => c.StartsWith("mud-button-group-")).Order(),
            nav.Find(".mm-nav-source").ClassList.Where(c => c.StartsWith("mud-button-group-")).Order());
        Assert.Equal(nav.Find($"{Switch} a").ClassList.OrderBy(c => c), gh.ClassList.OrderBy(c => c));
    }

    [Fact]
    public async Task Clicking_the_MCP_link_counts_an_mcp_chip_click()
    {
        var handler = new RecordingHandler();
        _ctx.Services.AddSingleton(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/space/") });
        var nav = Render("space", "space");
        await nav.Find(".mm-nav-mcp a").ClickAsync(new());
        var body = await handler.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("\"mcp_chip_click\"", body);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public TaskCompletionSource<string> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            First.TrySetResult(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public void The_switch_sends_only_the_space_and_city_nav_events()
    {
        // The nav events are Space and City only; the Connect tab events follow from the tab registry (design 02321 section 8).
        Assert.Equal(["mcp_chip_click", "nav_space", "nav_city", "connect_tab_mcp", "connect_tab_components", "connect_tab_pr-review",
            "connect_tab_transform", "connect_tab_tour"], UsageEvents.Names);
    }
}
