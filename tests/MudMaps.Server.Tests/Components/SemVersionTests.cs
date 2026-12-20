using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>Pin specs matched as NuGet resolves them, and the pinned clients' redirect rule (security review R2-4 F8, 02407 N-1).</summary>
public sealed class SemVersionTests
{
    [Fact]
    public async Task The_servers_github_client_and_the_generators_nuget_client_have_redirects_off()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Maps:ReposRoot", "/nonexistent");
            b.UseSetting("Maps:Sites:city", "/nonexistent");
        });
        var followed = 0;
        await using var server = await FakeServer.StartAsync(ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/moved"))
            {
                followed++;
                return Task.CompletedTask;
            }
            ctx.Response.StatusCode = 301;
            ctx.Response.Headers.Location = "/moved";
            return Task.CompletedTask;
        });
        var factoryClients = factory.Services.GetRequiredService<IHttpClientFactory>();
        // The server's PR client as Program.cs registers it, and the generator's NuGet client (security review N-1).
        var github = factoryClients.CreateClient(nameof(MudMaps.Server.GitHub.GitHubActivityClient));
        Assert.Equal(new Uri("https://api.github.com/"), github.BaseAddress);
        var nuget = TableGenCommand.NuGetClient();
        Assert.Equal(new Uri("https://api.nuget.org/"), nuget.BaseAddress);
        foreach (var http in new[] { github, nuget })
        {
            http.BaseAddress = server.Base;
            using var response = await http.GetAsync("repos/o/r/releases/latest");
            Assert.Equal(301, (int)response.StatusCode);
        }
        Assert.Equal(0, followed);
    }

    [Theory]
    [InlineData("9.14.0", "9.14.*", true)]
    [InlineData("9.14.3", "9.14.*", true)]
    [InlineData("9.13.0", "9.14.*", false)]
    [InlineData("8.15.0", "8.*", true)]
    [InlineData("9.0.0", "8.*", false)]
    [InlineData("9.1.0-preview.1", "9.1.*", false)]
    [InlineData("9.13.0", "9.13.0", true)]
    [InlineData("v9.13.0", "9.13.0", true)]
    [InlineData("9.13.1", "9.13.0", false)]
    [InlineData("9.5.0", "[9.0,10.0)", true)]
    [InlineData("10.0.0", "[9.0,10.0)", false)]
    [InlineData("1.0.0", "*", true)]
    public void Version_specs_are_matched_as_nuget_resolves_them(string version, string spec, bool expected)
    {
        Assert.Equal(expected, SemVersion.Parse(version)!.Satisfies(spec));
    }

    [Fact]
    public void Prereleases_sort_below_their_release_and_numeric_identifiers_numerically()
    {
        var sorted = new[] { "1.0.0", "1.0.0-rc.1", "1.0.0-beta.10", "1.0.0-beta.2", "0.9.9" }.Select(SemVersion.Parse).Order().Select(v => v!).ToList();
        Assert.Equal(["0.9.9", "1.0.0-beta.2", "1.0.0-beta.10", "1.0.0-rc.1", "1.0.0"],
            sorted.Select(v => string.Join('.', v.Numbers.Take(3)) + (v.IsPrerelease ? "-" + string.Join('.', v.Pre) : "")));
    }
}
