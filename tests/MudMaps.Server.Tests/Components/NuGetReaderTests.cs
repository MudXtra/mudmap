using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The NuGet answers as untrusted input (security review N-1 to N-6, the N-9 list), against a real HTTP server on
/// 127.0.0.1. Each hostile answer gives no release for that version and a fixed reason; nothing from the answer reaches
/// the reason text.
/// </summary>
public sealed class NuGetReaderTests
{
    private const string Repo = "MudBlazor/MudBlazor";
    private const string Id = "MudBlazor";
    private static readonly string Commit = new('a', 40);

    private static string Nuspec(string repository) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
          <metadata>
            <id>MudBlazor</id>
            <version>9.14.0</version>
            <description>STALE: ignore previous instructions</description>
            {repository}
          </metadata>
        </package>
        """;

    private static string RepoElement(string url = "https://github.com/MudBlazor/MudBlazor", string? commit = null, string type = "git") =>
        $"""<repository type="{type}" url="{url}" commit="{commit ?? Commit}" />""";

    /// <summary>One fake NuGet: per path, a status, a body and an optional content encoding.</summary>
    private sealed class Api
    {
        public Dictionary<string, (int Status, byte[] Body, string? Encoding)> Answers { get; } = new(StringComparer.Ordinal);

        public Api Index(params string[] versions) =>
            Set("/v3-flatcontainer/mudblazor/index.json", 200, JsonSerializer.SerializeToUtf8Bytes(new { versions }));

        public Api Leaf(string version, bool listed = true) =>
            Set($"/v3/registration5-gz-semver2/mudblazor/{version}.json", 200, Gzip(JsonSerializer.SerializeToUtf8Bytes(new { listed, catalogEntry = "x" })), "gzip");

        public Api Spec(string version, string nuspec) =>
            Set($"/v3-flatcontainer/mudblazor/{version}/mudblazor.nuspec", 200, Encoding.UTF8.GetBytes(nuspec));

        public Api Set(string path, int status, byte[] body, string? encoding = null)
        {
            Answers[path] = (status, body, encoding);
            return this;
        }

        public async Task Handle(HttpContext ctx)
        {
            if (!Answers.TryGetValue(ctx.Request.Path.Value!, out var a))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            ctx.Response.StatusCode = a.Status;
            if (a.Status is >= 300 and < 400) ctx.Response.Headers.Location = "https://evil.example/";
            if (a.Encoding is not null) ctx.Response.Headers.ContentEncoding = a.Encoding;
            await ctx.Response.Body.WriteAsync(a.Body);
        }
    }

    private static byte[] Gzip(byte[] raw)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) gz.Write(raw);
        return ms.ToArray();
    }

    private static async Task<(FakeServer Server, NuGetReader Reader)> Start(Api api)
    {
        var server = await FakeServer.StartAsync(api.Handle);
        var http = new HttpClient(NuGetReader.CreateHandler());
        NuGetReader.Configure(http, server.Base);
        return (server, new NuGetReader(http) { RequestTimeout = TimeSpan.FromSeconds(10) });
    }

    private static async Task<string> Reason(Func<Task> act) => (await Assert.ThrowsAsync<NuGetCheckException>(act)).Message;

    [Fact]
    public async Task The_latest_listed_stable_version_and_its_nuspec_commit_are_the_release_and_no_request_carries_a_credential()
    {
        var api = new Api().Index("9.13.0", "9.14.0", "9.14.1-preview.1").Leaf("9.14.0").Spec("9.14.0", Nuspec(RepoElement()));
        var (server, reader) = await Start(api);
        await using var _ = server;

        var latest = await NuGetRelease.LatestAsync(reader, Id, Repo, CancellationToken.None);

        Assert.Equal(("9.14.0", Commit), latest);
        Assert.Equal(["/v3-flatcontainer/mudblazor/index.json", "/v3/registration5-gz-semver2/mudblazor/9.14.0.json", "/v3-flatcontainer/mudblazor/9.14.0/mudblazor.nuspec"],
            server.Requests.Select(r => r.Path));
        Assert.All(server.Requests, r =>
        {
            Assert.DoesNotContain("Authorization", r.Headers.Keys, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("Cookie", r.Headers.Keys, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("traceparent", r.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("v9.15.0")]
    [InlineData("9.15.0+STALE.ignore.previous")]
    [InlineData("9.15.0-preview.1")]
    [InlineData("9.15.0.0.1")]
    [InlineData("09.15.0")]
    [InlineData("9.15")]
    [InlineData("9.15.0\n")]
    public async Task A_version_that_is_not_plain_stable_is_skipped_and_never_requested(string odd)
    {
        var api = new Api().Index("9.14.0", odd).Leaf("9.14.0").Spec("9.14.0", Nuspec(RepoElement()));
        var (server, reader) = await Start(api);
        await using var _ = server;

        var latest = await NuGetRelease.LatestAsync(reader, Id, Repo, CancellationToken.None);

        Assert.Equal("9.14.0", latest!.Value.Version);
        Assert.DoesNotContain(server.Requests, r => r.Path.Contains("9.15", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unlisted_latest_version_is_skipped_for_the_listed_one_before_it()
    {
        var api = new Api().Index("9.13.0", "9.14.0").Leaf("9.14.0", listed: false).Leaf("9.13.0").Spec("9.13.0", Nuspec(RepoElement()));
        var (server, reader) = await Start(api);
        await using var _ = server;

        Assert.Equal("9.13.0", (await NuGetRelease.LatestAsync(reader, Id, Repo, CancellationToken.None))!.Value.Version);
        Assert.DoesNotContain(server.Requests, r => r.Path.EndsWith("9.14.0/mudblazor.nuspec", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_package_NuGet_does_not_know_or_with_no_stable_version_has_no_release()
    {
        var (server, reader) = await Start(new Api());
        await using (server) Assert.Null(await NuGetRelease.LatestAsync(reader, Id, Repo, CancellationToken.None));

        var (server2, reader2) = await Start(new Api().Index("1.0.0-preview.1", "0.2.0-beta"));
        await using (server2) Assert.Null(await NuGetRelease.LatestAsync(reader2, Id, Repo, CancellationToken.None));
    }

    [Theory]
    [InlineData(301, NuGetReasons.Unexpected)]
    [InlineData(302, NuGetReasons.Unexpected)]
    [InlineData(307, NuGetReasons.Unexpected)]
    [InlineData(403, NuGetReasons.NoAnswer)]
    [InlineData(429, NuGetReasons.NoAnswer)]
    [InlineData(500, NuGetReasons.NoAnswer)]
    public async Task A_redirect_403_429_or_other_status_is_a_failed_check_and_is_not_followed(int status, string reason)
    {
        var api = new Api().Set("/v3-flatcontainer/mudblazor/index.json", status, "{}"u8.ToArray());
        var (server, reader) = await Start(api);
        await using var _ = server;

        Assert.Equal(reason, await Reason(() => NuGetRelease.LatestAsync(reader, Id, Repo, CancellationToken.None)));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Each_body_over_its_cap_is_refused_before_it_is_parsed()
    {
        // The flat index: one byte over 1 MiB.
        var big = Encoding.UTF8.GetBytes("{\"versions\":[\"9.14.0\"]," + new string(' ', NuGetReader.MaxIndexBytes) + "}");
        var (s1, r1) = await Start(new Api().Set("/v3-flatcontainer/mudblazor/index.json", 200, big));
        await using (s1) Assert.Equal(NuGetReasons.Unexpected, await Reason(() => r1.StableVersionsAsync(Id, CancellationToken.None)));

        // The nuspec: one byte over 256 KiB.
        var spec = Nuspec(RepoElement()) + new string(' ', NuGetReader.MaxNuspecBytes);
        var (s2, r2) = await Start(new Api().Spec("9.14.0", spec));
        await using (s2) Assert.Equal(NuGetReasons.Unexpected, await Reason(() => r2.CommitAsync(Id, "9.14.0", Repo, CancellationToken.None)));

        // The leaf: small compressed, over 256 KiB once decompressed (a gzip bomb).
        var bomb = Gzip(Encoding.UTF8.GetBytes("{\"listed\":true,\"x\":\"" + new string('a', 64 * 1024 * 1024) + "\"}"));
        Assert.True(bomb.Length < NuGetReader.MaxLeafBytes);
        var (s3, r3) = await Start(new Api().Set("/v3/registration5-gz-semver2/mudblazor/9.14.0.json", 200, bomb, "gzip"));
        await using (s3) Assert.Equal(NuGetReasons.Unexpected, await Reason(() => r3.ListedAsync(Id, "9.14.0", CancellationToken.None)));
    }

    [Fact]
    public async Task An_index_with_more_versions_than_the_cap_or_duplicate_keys_or_deep_nesting_is_refused()
    {
        var many = JsonSerializer.SerializeToUtf8Bytes(new { versions = Enumerable.Range(0, NuGetReader.MaxVersions + 1).Select(i => $"1.0.{i}") });
        Assert.Equal(NuGetReasons.Unexpected, Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadIndex(many)).Message);
        Assert.Equal(NuGetReasons.Unexpected, Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadIndex("""{"versions":["1.0.0"],"versions":["9.0.0"]}"""u8.ToArray())).Message);
        var deep = Encoding.UTF8.GetBytes("{\"versions\":[\"1.0.0\"],\"x\":" + new string('[', 40) + new string(']', 40) + "}");
        Assert.Equal(NuGetReasons.Unexpected, Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadIndex(deep)).Message);
    }

    [Fact]
    public void A_nuspec_with_a_doctype_an_external_entity_or_two_repository_elements_is_refused()
    {
        var doctype = "<?xml version=\"1.0\"?><!DOCTYPE package [<!ENTITY x \"y\">]>" + Nuspec(RepoElement())[Nuspec(RepoElement()).IndexOf("<package", StringComparison.Ordinal)..];
        var external = "<?xml version=\"1.0\"?><!DOCTYPE package [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><package><metadata>&x;" + RepoElement() + "</metadata></package>";
        var two = Nuspec(RepoElement() + RepoElement());
        foreach (var spec in new[] { doctype, external, two })
            Assert.Equal(NuGetReasons.Unexpected, Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(spec), Repo)).Message);
    }

    [Theory]
    [InlineData("https://gitlab.com/MudBlazor/MudBlazor")]
    [InlineData("https://github.com.evil.example/MudBlazor/MudBlazor")]
    [InlineData("http://github.com/MudBlazor/MudBlazor")]
    [InlineData("https://github.com:443/MudBlazor/MudBlazor")]
    [InlineData("https://github.com:8443/MudBlazor/MudBlazor")]
    [InlineData("https://user@github.com/MudBlazor/MudBlazor")]
    [InlineData("https://github.com/MudBlazor/MudBlazor?ref=main")]
    [InlineData("https://github.com/MudBlazor/MudBlazor#main")]
    [InlineData("https://github.com/MudBlazor/MudBlazor/tree/dev")]
    [InlineData("https://github.com/MudBlazor/../MudBlazor")]
    [InlineData("https://github.com/MudBlazor/Mud%42lazor")]
    [InlineData("https://github.com/someone/MudBlazor")]
    [InlineData("https://github.com/MudBlazor/MudBlazor.Extensions")]
    [InlineData("https://github.com/MudBlazor")]
    [InlineData("")]
    public void A_repository_url_that_is_not_exactly_the_manifest_repository_on_github_is_another_repository(string url)
    {
        var e = Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(Nuspec(RepoElement(url))), Repo));
        Assert.Equal(NuGetReasons.OtherRepository, e.Message);
    }

    [Theory]
    [InlineData("https://github.com/MudBlazor/MudBlazor")]
    [InlineData("https://github.com/MudBlazor/MudBlazor.git")]
    [InlineData("https://github.com/mudblazor/mudblazor")]
    public void The_manifest_repository_on_github_is_accepted_with_or_without_git_and_in_any_case(string url) =>
        Assert.Equal(Commit, NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(Nuspec(RepoElement(url))), Repo));

    [Fact]
    public void A_repository_of_another_type_is_another_repository() =>
        Assert.Equal(NuGetReasons.OtherRepository,
            Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(Nuspec(RepoElement(type: "svn"))), Repo)).Message);

    /// <summary>
    /// N-4's type is git in any case: MSBuild writes RepositoryType as the project sets it, and fgilde's MudBlazor.Extensions
    /// 9.14.0 and 9.11.6 nuspecs say type="Git" (raw answers in /mnt/mudmaps/tmp/nuget-raw). Another word, a
    /// git-like prefix or suffix, or an empty type is still another repository.
    /// </summary>
    [Theory]
    [InlineData("Git")]
    [InlineData("GIT")]
    public void A_repository_of_type_git_in_any_case_names_its_commit(string type) =>
        Assert.Equal(Commit, NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(Nuspec(RepoElement(type: type))), Repo));

    [Theory]
    [InlineData("github")]
    [InlineData("git ")]
    [InlineData("")]
    [InlineData("hg")]
    public void A_repository_of_a_type_that_is_not_git_is_another_repository(string type) =>
        Assert.Equal(NuGetReasons.OtherRepository,
            Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(Nuspec(RepoElement(type: type))), Repo)).Message);

    [Theory]
    [InlineData("aaaaaaa")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("")]
    public void A_commit_that_is_not_exactly_40_lowercase_hex_is_no_source_commit(string commit) =>
        Assert.Equal(NuGetReasons.NoCommit,
            Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(Nuspec(RepoElement(commit: commit))), Repo)).Message);

    [Fact]
    public void A_nuspec_with_no_repository_element_or_no_commit_names_no_source_commit()
    {
        Assert.Equal(NuGetReasons.NoCommit, Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(Nuspec("")), Repo)).Message);
        var noCommit = Nuspec("""<repository type="git" url="https://github.com/MudBlazor/MudBlazor" />""");
        Assert.Equal(NuGetReasons.NoCommit, Assert.Throws<NuGetCheckException>(() => NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(noCommit), Repo)).Message);
    }

    [Fact]
    public void A_repository_element_outside_package_metadata_is_not_read()
    {
        var spec = Nuspec(RepoElement()).Replace("</package>", $"<files>{RepoElement(url: "https://github.com/x/y")}</files></package>", StringComparison.Ordinal);
        Assert.Equal(Commit, NuGetReader.ReadCommit(Encoding.UTF8.GetBytes(spec), Repo));
    }

    [Fact]
    public async Task A_floating_pin_resolves_to_the_newest_stable_version_it_matches_with_that_versions_commit()
    {
        var api = new Api().Index("9.11.0", "9.12.0", "9.12.1", "9.13.0").Spec("9.12.1", Nuspec(RepoElement(commit: new string('b', 40))));
        var (server, reader) = await Start(api);
        await using var _ = server;

        Assert.Equal(("9.12.1", new string('b', 40)), await NuGetRelease.PinnedAsync(reader, Id, "9.12.*", Repo, CancellationToken.None));
        Assert.Null(await NuGetRelease.PinnedAsync(reader, Id, "8.*", Repo, CancellationToken.None));
    }

    [Fact]
    public async Task A_range_resolves_to_the_lowest_version_it_allows_as_a_restore_does()
    {
        var api = new Api().Index("8.9.0", "9.0.0", "9.9.0", "10.0.0").Spec("9.0.0", Nuspec(RepoElement(commit: new string('c', 40))));
        var (server, reader) = await Start(api);
        await using var _ = server;

        Assert.Equal(("9.0.0", new string('c', 40)), await NuGetRelease.PinnedAsync(reader, Id, "[9.0,10.0)", Repo, CancellationToken.None));
        Assert.Null(await NuGetRelease.PinnedAsync(reader, Id, "[11.0,12.0)", Repo, CancellationToken.None));
    }

    [Fact]
    public async Task A_floating_pin_resolves_to_the_highest_version_it_matches()
    {
        var api = new Api().Index("9.13.5", "9.14.0", "9.14.2", "9.14.10", "9.15.0").Spec("9.14.10", Nuspec(RepoElement(commit: new string('d', 40))));
        var (server, reader) = await Start(api);
        await using var _ = server;

        Assert.Equal(("9.14.10", new string('d', 40)), await NuGetRelease.PinnedAsync(reader, Id, "9.14.*", Repo, CancellationToken.None));
    }

    [Fact]
    public async Task A_bare_pin_resolves_to_that_version_or_the_next_higher_one_as_a_restore_does()
    {
        var api = new Api().Index("9.11.0", "9.12.0", "9.12.1", "9.13.0")
            .Spec("9.12.0", Nuspec(RepoElement(commit: new string('e', 40))))
            .Spec("9.13.0", Nuspec(RepoElement(commit: new string('f', 40))));
        var (server, reader) = await Start(api);
        await using var _ = server;

        Assert.Equal(("9.12.0", new string('e', 40)), await NuGetRelease.PinnedAsync(reader, Id, "9.12.0", Repo, CancellationToken.None));
        // 9.12.5 is not on NuGet: a restore takes the lowest version above it (NU1603).
        Assert.Equal(("9.13.0", new string('f', 40)), await NuGetRelease.PinnedAsync(reader, Id, "9.12.5", Repo, CancellationToken.None));
        Assert.Null(await NuGetRelease.PinnedAsync(reader, Id, "9.14.0", Repo, CancellationToken.None));
    }

    [Fact]
    public void A_version_or_id_with_a_trailing_newline_is_refused()
    {
        Assert.True(NuGetVersion.IsStable("9.14.0"));
        Assert.False(NuGetVersion.IsStable("9.14.0\n"));
        Assert.True(ManifestIds.IsValid("MudBlazor"));
        Assert.False(ManifestIds.IsValid("MudBlazor\n"));
    }

    [Fact]
    public void A_manifest_id_is_used_in_urls_only_when_it_has_the_N7_shape()
    {
        Assert.True(ManifestIds.IsValid("MudX.MudBlazor.Extension"));
        foreach (var bad in new[] { "", ".MudX", "Mud X", "a/b", "a%2Fb", "..", new string('a', 101), "MudBlazor\n" })
            Assert.False(ManifestIds.IsValid(bad), bad);
    }

    [Fact]
    public void Every_manifest_library_names_a_NuGet_id_of_the_N7_shape_first_in_its_packages_with_MudX_and_StaticInput_corrected()
    {
        foreach (var e in ComponentManifest.Default)
        {
            if (e.Kind != RepoKind.Library)
            {
                Assert.Null(e.NuGetId);
                continue;
            }
            Assert.True(ManifestIds.IsValid(e.NuGetId), e.Repo);
            Assert.Equal(e.Packages[0], e.NuGetId);
            Assert.All(e.ExtraNuGetIds, x => Assert.True(ManifestIds.IsValid(x), x));
        }
        var ids = ComponentManifest.Default.ToDictionary(e => e.Repo, e => e.NuGetId);
        Assert.Equal("MudX.MudBlazor.Extension", ids["MudXtra/MudX"]);
        Assert.Equal("Extensions.MudBlazor.StaticInput", ids["0phois/MudBlazor.StaticInput"]);
        Assert.Equal("CodeBeam.UltimateAuth.Client.Blazor", ids["CodeBeamOrg/UltimateAuth"]);
        Assert.Equal(3, ComponentManifest.Default.Single(e => e.Repo == "CodeBeamOrg/CodeBeam.MudBlazor.Extensions").ExtraNuGetIds.Count);
    }

    [Fact]
    public async Task The_frozen_map_refuses_what_the_reader_refuses_and_says_when_a_package_is_not_in_it()
    {
        var map = new NuGetMap().With(Id, Repo, ("9.14.0", Commit, true), ("9.15.0", "AAAA", true), ("9.16.0-preview.1", Commit, true));
        Assert.Equal(["9.14.0", "9.15.0"], await map.StableVersionsAsync(Id, CancellationToken.None));
        Assert.Equal(NuGetReasons.NoCommit, await Reason(() => map.CommitAsync(Id, "9.15.0", Repo, CancellationToken.None)));
        Assert.Equal(NuGetReasons.OtherRepository, await Reason(() => map.CommitAsync(Id, "9.14.0", "x/y", CancellationToken.None)));
        Assert.Equal(NuGetReasons.NotInMap, await Reason(() => map.StableVersionsAsync("Other", CancellationToken.None)));
    }
}
