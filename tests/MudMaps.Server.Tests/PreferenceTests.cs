using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MudMaps.Server.Maps;

namespace MudMaps.Server.Tests;

/// <summary>The saved-app cookie: what counts as a saved app, and what the server does with it.</summary>
public class PreferenceTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("city", "city")]
    [InlineData("City", null)] // the app list is matched exactly; a renamed site's stale value is dropped, not followed
    [InlineData("notanapp", null)]
    [InlineData("colony", null)] // a retired app, still in some visitors' cookies
    [InlineData("islands", null)]
    public void Only_a_real_app_name_counts_as_a_saved_choice(string? value, string? expected)
        => Assert.Equal(expected, AppPreference.Read(value, AppPreference.Offered(["city", "space"])));

    [Fact]
    public void The_server_offers_the_same_apps_as_the_switch()
        // The switch's apps are visible through the nav events it sends: one nav_<app> per offered app, in order.
        => Assert.Equal(MudMaps.Shared.UsageEvents.Names.Where(n => n.StartsWith("nav_", StringComparison.Ordinal)),
            AppPreference.Listed.Select(a => "nav_" + a));

    [Fact]
    public void Only_offered_apps_this_deployment_serves_are_offered()
    {
        Assert.Equal(["space", "city"], AppPreference.Offered(["city", "space"]));
        Assert.Equal(["city"], AppPreference.Offered(["city", "notlisted"]));
    }

    [Theory]
    [InlineData("colony")]
    [InlineData("islands")]
    public async Task A_saved_colony_or_islands_shows_the_chooser_and_the_next_pick_is_saved(string saved)
    {
        var client = App().CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", $"mm-app={saved}");

        var response = await client.GetAsync("/");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("text/html", response.Content.Headers.ContentType?.ToString());
        Assert.Contains("<a href=\"city/\">", await response.Content.ReadAsStringAsync());

        // Picking City from it replaces the stale value.
        var pick = await client.GetAsync("/city/");
        var cookie = Assert.Single(pick.Headers.TryGetValues("Set-Cookie", out var values) ? values : []);
        Assert.StartsWith("mm-app=city", cookie);
    }

    [Fact]
    public async Task The_chooser_lists_only_space_and_city_in_that_order()
    {
        var html = await App().CreateClient().GetStringAsync("/");
        var links = System.Text.RegularExpressions.Regex.Matches(html, "<a href=\"([^\"]*)\"").Select(m => m.Groups[1].Value);
        // The source link comes first, just before the list; the app links are the relative ones after it.
        Assert.Equal(["https://github.com/MudXtra/mudmap", "space/", "city/"], links);
        Assert.DoesNotContain("colony", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("islands", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Archipelago", html);
    }

    [Theory]
    [InlineData("/colony")]
    [InlineData("/colony/")]
    [InlineData("/colony/index.html")]
    [InlineData("/colony/connect")]
    [InlineData("/colony/_framework/dotnet.native.wasm?x=1")]
    [InlineData("/islands")]
    [InlineData("/islands/")]
    [InlineData("/islands/css/app.css")]
    [InlineData("/islands?next=https://evil.example/")]
    [InlineData("/colony//evil.example/")]
    public async Task An_old_colony_or_islands_address_goes_to_the_chooser_at_a_fixed_address(string path)
    {
        var client = App().CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", "mm-app=space");

        var response = await client.GetAsync(path);

        Assert.Equal(System.Net.HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/apps", response.Headers.Location?.OriginalString); // nothing from the request, not even the query
        Assert.False(response.Headers.Contains("Set-Cookie")); // a saved Space is left alone
        var chooser = await client.GetAsync("/apps");
        Assert.Equal(System.Net.HttpStatusCode.OK, chooser.StatusCode);
        Assert.Contains("<h1>Mud Maps</h1>", await chooser.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/mudmap/colony", "/mudmap/apps")]
    [InlineData("/mudmap/islands/deeper/page", "/mudmap/apps")]
    public async Task Under_a_path_base_the_chooser_address_is_the_configured_base(string path, string target)
    {
        var app = App().WithWebHostBuilder(b => b.UseSetting("Maps:PathBase", "/mudmap"));
        var response = await app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync(path);
        Assert.Equal(System.Net.HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(target, response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("/colonyx/")] // only the exact segment is retired
    [InlineData("/city/colony")]
    public async Task Only_the_retired_segments_redirect(string path)
    {
        var response = await App().CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync(path);
        Assert.NotEqual(System.Net.HttpStatusCode.Found, response.StatusCode);
    }

    [Fact]
    public async Task The_root_sends_them_back_to_the_app_they_last_opened()
    {
        var client = App().CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", "mm-app=city");

        var response = await client.GetAsync("/");

        Assert.Equal(System.Net.HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/city/", response.Headers.Location?.ToString());
        // Reading the choice back must not rewrite it: only opening an app does that.
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/apps")]
    public async Task The_chooser_links_to_the_source_repository_as_a_plain_link_before_the_app_list(string path)
    {
        var html = await App().CreateClient().GetStringAsync(path);
        const string link = "<a href=\"https://github.com/MudXtra/mudmap\">View on GitHub</a>";
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(html, System.Text.RegularExpressions.Regex.Escape(link)));
        Assert.True(html.IndexOf(link, StringComparison.Ordinal) < html.IndexOf("<ul>", StringComparison.Ordinal));
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_root_is_the_chooser_for_anyone_with_nothing_saved()
    {
        var response = await App().CreateClient().GetAsync("/");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("text/html", response.Content.Headers.ContentType?.ToString());
    }

    [Fact]
    public async Task Apps_is_the_full_list_even_when_a_choice_is_saved()
    {
        var client = App().CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", "mm-app=city");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/apps")).StatusCode);
    }

    [Fact]
    public async Task Opening_an_app_records_it_for_next_time()
    {
        // The test host has no built site folders, so the page itself is a 404 — the header is still the answer here.
        var response = await App().CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .GetAsync("/space/");
        var cookie = Assert.Single(response.Headers.TryGetValues("Set-Cookie", out var values) ? values : []);
        Assert.StartsWith("mm-app=space", cookie);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase); // shared by every app on the host
        Assert.Contains("max-age=31536000", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase); // no script needs it
    }

    private static WebApplicationFactory<Program> App() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Maps:ReposRoot", "/nonexistent");
        b.UseSetting("Usage:StateFile", Path.Combine(Path.GetTempPath(), $"mudmaps-usage-{Guid.NewGuid():N}.json"));
        b.ConfigureServices(s =>
        {
            foreach (var d in s.Where(d => d.ImplementationType == typeof(MapRefreshService)).ToList()) s.Remove(d);
        });
    });
}
