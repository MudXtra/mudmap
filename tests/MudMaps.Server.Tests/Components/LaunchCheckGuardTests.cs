namespace MudMaps.Server.Tests.Components;

/// <summary>security review LC-2: the launch check's NuGet client guards, offline.</summary>
public sealed class LaunchCheckGuardTests
{
    [Theory]
    [InlineData("https://api.nuget.org/v3/catalog0/data/2026.11.01.22.56.04/mudblazor.markdown.9.12.0.json", true)]
    [InlineData("http://api.nuget.org/v3/catalog0/x.json", false)]
    [InlineData("https://api.nuget.org.evil.example/v3/x.json", false)]
    [InlineData("https://evil.example/v3/x.json", false)]
    [InlineData("https://user@api.nuget.org/v3/x.json", false)]
    [InlineData("https://api.nuget.org:8443/v3/x.json", false)]
    [InlineData("v3/relative.json", false)]
    public void Only_api_nuget_org_over_https_is_followed(string url, bool ok) => Assert.Equal(ok, LaunchFixture.IsNuGetUrl(url));

    [Theory]
    [InlineData("mudblazor.markdown", true)]
    [InlineData("Microsoft.AspNetCore.Components.Web", true)]
    [InlineData("../etc", false)]
    [InlineData("a/b", false)]
    [InlineData(".hidden", false)]
    [InlineData("a..b", false)]
    [InlineData("a b", false)]
    [InlineData("", false)]
    public void A_package_id_follows_NuGets_rules(string id, bool ok) => Assert.Equal(ok, LaunchFixture.ValidId(id));

    [Theory]
    [InlineData("9.12.0", true)]
    [InlineData("1.0.0-beta.1+build.5", true)]
    [InlineData("../1.0", false)]
    [InlineData("1.0/../../x", false)]
    [InlineData("v1.0", false)]
    [InlineData("1..0", false)]
    public void A_package_version_follows_NuGets_rules(string v, bool ok) => Assert.Equal(ok, LaunchFixture.ValidVersion(v));

    [Fact]
    public void The_download_caps_are_the_ones_the_security_review_set() =>
        Assert.Equal((256L * 1024 * 1024, 1024 * 1024), (LaunchFixture.MaxPackageBytes, LaunchFixture.MaxNuspecBytes));
}
