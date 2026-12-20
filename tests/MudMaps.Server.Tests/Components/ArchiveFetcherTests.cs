using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>security review R2-3 (F3): the archive fetch, against a fake codeload on 127.0.0.1.</summary>
public sealed class ArchiveFetcherTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string Other = "fedcba9876543210fedcba9876543210fedcba98";
    private static readonly ManifestEntry Entry = new("owner/Repo", RepoKind.Library, ["src/Lib"], "MIT", []);
    private const string Top = "Repo-" + Sha + "/";

    private static byte[] Archive(string? commit, Action<TarWriter> entries)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            if (commit is not null) w.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = commit }));
            entries(w);
        }
        return ms.ToArray();
    }

    private static void File(TarWriter w, string name, string text) => File(w, name, Encoding.UTF8.GetBytes(text));

    private static void File(TarWriter w, string name, byte[] bytes) =>
        w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes) });

    private static byte[] Normal(string? commit = Sha) => Archive(commit, w =>
    {
        File(w, Top + "LICENSE", "MIT text");
        File(w, Top + "Directory.Build.props", "<Project/>");
        File(w, Top + "src/Lib/Lib.csproj", "<Project/>");
        File(w, Top + "src/Lib/A.cs", "class A {}");
        File(w, Top + "src/Lib/B.razor", "@code {}");
        File(w, Top + "src/Lib/readme.md", "not kept");
        File(w, Top + "docs/Doc.cs", "outside the library path");
    });

    private static async Task<(FakeServer Server, ArchiveFetcher Fetcher)> Serve(Func<HttpContext, Task> handler, ArchiveLimits? limits = null)
    {
        var server = await FakeServer.StartAsync(handler);
        var http = new HttpClient(ArchiveFetcher.CreateHandler());
        ArchiveFetcher.Configure(http, server.Base);
        return (server, new ArchiveFetcher(http, limits ?? new ArchiveLimits()));
    }

    private static Func<HttpContext, Task> Bytes(byte[] body) => async ctx =>
    {
        ctx.Response.ContentType = "application/x-gzip";
        await ctx.Response.Body.WriteAsync(body);
    };

    [Fact]
    public async Task An_archive_at_the_commit_with_a_matching_pax_commit_is_read_and_filtered()
    {
        var (server, fetcher) = await Serve(Bytes(Normal()));
        await using var _ = server;

        var archive = await fetcher.FetchAsync(Entry, Sha, CancellationToken.None);

        Assert.Equal(Sha, archive.Commit);
        Assert.Equal(["Directory.Build.props", "LICENSE", "src/Lib/A.cs", "src/Lib/B.razor", "src/Lib/Lib.csproj"], archive.Files.Select(f => f.Path).Order());
        var seen = Assert.Single(server.Requests);
        // Fetched by commit sha, never by tag ref.
        Assert.Equal($"/owner/Repo/tar.gz/{Sha}", seen.Path);
    }

    [Fact]
    public async Task The_codeload_request_carries_no_authorization_or_api_key()
    {
        var (server, fetcher) = await Serve(Bytes(Normal()));
        await using var _ = server;

        await fetcher.FetchAsync(Entry, Sha, CancellationToken.None);

        var seen = Assert.Single(server.Requests);
        Assert.DoesNotContain("Authorization", seen.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("X-API-Key", seen.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Cookie", seen.Headers.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_production_codeload_client_adds_no_auth_and_follows_no_redirect()
    {
        // The client as the generator builds it (; Program.cs registered it at c509d47), pointed at the fake:
        // nothing in its pipeline adds credentials.
        var redirectTarget = 0;
        await using var server = await FakeServer.StartAsync(async ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/elsewhere"))
            {
                redirectTarget++;
                await ctx.Response.Body.WriteAsync(Normal());
                return;
            }
            if (ctx.Request.Path.Value!.Contains(Other, StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 302;
                ctx.Response.Headers.Location = "/elsewhere";
                return;
            }
            await ctx.Response.Body.WriteAsync(Normal());
        });
        using var http = TableGenCommand.CodeloadClient();
        Assert.Equal(ArchiveFetcher.CodeloadBase, http.BaseAddress);
        Assert.Null(http.DefaultRequestHeaders.Authorization);
        http.BaseAddress = server.Base;
        var fetcher = new ArchiveFetcher(http, new ArchiveLimits());

        await fetcher.FetchAsync(Entry, Sha, CancellationToken.None);
        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Other, CancellationToken.None));

        Assert.Equal("redirect refused", ex.Message);
        Assert.Equal(0, redirectTarget);
        Assert.All(server.Requests, r => Assert.DoesNotContain("Authorization", r.Headers.Keys, StringComparer.OrdinalIgnoreCase));
        Assert.False(ArchiveFetcher.CreateHandler().AllowAutoRedirect);
    }

    [Theory]
    [InlineData(Other, "archive commit does not match")]
    [InlineData(null, "archive carries no commit")]
    public async Task A_pax_commit_that_is_missing_or_different_is_refused(string? commit, string reason)
    {
        var (server, fetcher) = await Serve(Bytes(Normal(commit)));
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));

        Assert.Equal(reason, ex.Message);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Any_redirect_is_a_failure(int status)
    {
        var (server, fetcher) = await Serve(ctx =>
        {
            ctx.Response.StatusCode = status;
            ctx.Response.Headers.Location = "https://example.invalid/x";
            return Task.CompletedTask;
        });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));

        Assert.Equal("redirect refused", ex.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task The_compressed_cap_is_enforced()
    {
        var random = new byte[64 * 1024];
        Random.Shared.NextBytes(random);
        var body = Archive(Sha, w => File(w, Top + "src/Lib/Noise.cs", random));
        var (server, fetcher) = await Serve(Bytes(body), new ArchiveLimits { MaxCompressedBytes = 16 * 1024 });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Equal("over the compressed cap", ex.Message);
    }

    [Fact]
    public async Task A_decompression_bomb_hits_the_uncompressed_cap()
    {
        var zeros = new byte[64 * 1024 * 1024];
        var body = Archive(Sha, w => File(w, Top + "docs/zeros.bin", zeros));
        Assert.True(body.Length < 1024 * 1024, $"bomb is {body.Length} bytes compressed");
        var (server, fetcher) = await Serve(Bytes(body), new ArchiveLimits { MaxUncompressedBytes = 8 * 1024 * 1024 });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Contains(ex.Message, new[] { "over the uncompressed cap", "bad tar header" });
    }

    [Fact]
    public async Task The_entry_cap_is_enforced()
    {
        var body = Archive(Sha, w =>
        {
            for (var i = 0; i < 30; i++) File(w, Top + $"docs/f{i}.txt", "x");
        });
        var (server, fetcher) = await Serve(Bytes(body), new ArchiveLimits { MaxEntries = 10 });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Equal("over the entry cap", ex.Message);
    }

    [Fact]
    public async Task A_kept_file_over_the_per_file_cap_is_skipped_and_reported()
    {
        var body = Archive(Sha, w =>
        {
            File(w, Top + "src/Lib/Huge.cs", new string('a', 4096));
            File(w, Top + "src/Lib/Small.cs", "class S {}");
        });
        var (server, fetcher) = await Serve(Bytes(body), new ArchiveLimits { MaxFileBytes = 1024 });
        await using var _ = server;

        var archive = await fetcher.FetchAsync(Entry, Sha, CancellationToken.None);

        Assert.Equal(["src/Lib/Small.cs"], archive.Files.Select(f => f.Path));
        Assert.Equal([new FileFailure("src/Lib/Huge.cs", "over the per-file size cap")], archive.Failures);
    }

    [Fact]
    public async Task The_header_cap_is_enforced_on_pax_records()
    {
        var longName = Top + "src/Lib/" + new string('n', 100 * 1024) + ".cs";
        var body = Archive(Sha, w => File(w, longName, "x"));
        var (server, fetcher) = await Serve(Bytes(body), new ArchiveLimits { MaxHeaderBytes = 64 * 1024 });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Equal("over the header cap", ex.Message);
    }

    [Fact]
    public async Task A_gnu_long_name_over_the_header_cap_is_refused()
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new TarWriter(gz, TarEntryFormat.Gnu, leaveOpen: true))
        {
            w.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, Top + "src/Lib/" + new string('n', 100 * 1024) + ".cs") { DataStream = new MemoryStream([1]) });
        }
        var (server, fetcher) = await Serve(Bytes(ms.ToArray()), new ArchiveLimits { MaxHeaderBytes = 64 * 1024 });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Equal("over the header cap", ex.Message);
    }

    [Fact]
    public async Task The_kept_bytes_cap_is_enforced()
    {
        var body = Archive(Sha, w =>
        {
            File(w, Top + "src/Lib/A.cs", new string('a', 1500));
            File(w, Top + "src/Lib/B.cs", new string('b', 1500));
        });
        var (server, fetcher) = await Serve(Bytes(body), new ArchiveLimits { MaxKeptBytes = 2048 });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Equal("over the kept-bytes cap", ex.Message);
    }

    [Fact]
    public async Task Links_devices_dot_dot_and_absolute_entries_are_never_kept()
    {
        var body = Archive(Sha, w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, Top + "src/Lib/Link.cs") { LinkName = "/etc/passwd" });
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, Top + "src/Lib/Hard.cs") { LinkName = Top + "src/Lib/A.cs" });
            w.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, Top + "src/Lib/Fifo.cs"));
            File(w, Top + "src/Lib/../../../etc/Escape.cs", "class E {}");
            File(w, "/abs/src/Lib/Abs.cs", "class Abs {}");
            File(w, Top + "src/Lib/A.cs", "class A {}");
        });
        var (server, fetcher) = await Serve(Bytes(body));
        await using var _ = server;

        var archive = await fetcher.FetchAsync(Entry, Sha, CancellationToken.None);

        Assert.Equal(["src/Lib/A.cs"], archive.Files.Select(f => f.Path));
        Assert.Equal(2, archive.Failures.Count(f => f.Reason == "entry path refused"));
    }

    [Fact]
    public async Task A_server_that_never_answers_times_out()
    {
        var (server, fetcher) = await Serve(async ctx => await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted),
            new ArchiveLimits { Timeout = TimeSpan.FromMilliseconds(500) });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Equal("timed out", ex.Message);
    }

    [Fact]
    public async Task A_slow_drip_fails_the_throughput_rule()
    {
        var body = Normal();
        var (server, fetcher) = await Serve(async ctx =>
        {
            ctx.Response.ContentType = "application/x-gzip";
            for (var i = 0; i < body.Length; i++)
            {
                await ctx.Response.Body.WriteAsync(body.AsMemory(i, 1), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                await Task.Delay(50, ctx.RequestAborted);
            }
        }, new ArchiveLimits { MinBytesPerSecond = 1024 * 1024, ThroughputGrace = TimeSpan.FromMilliseconds(300), Timeout = TimeSpan.FromSeconds(20) });
        await using var _ = server;

        var ex = await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, Sha, CancellationToken.None));
        Assert.Equal("too slow", ex.Message);
    }

    [Theory]
    [InlineData("not-a-sha")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF01234567")]
    [InlineData("refs/tags/v1")]
    public async Task Only_a_commit_sha_is_ever_requested(string commit)
    {
        var (server, fetcher) = await Serve(Bytes(Normal()));
        await using var _ = server;

        await Assert.ThrowsAsync<ArchiveRejectedException>(() => fetcher.FetchAsync(Entry, commit, CancellationToken.None));
        Assert.Empty(server.Requests);
    }
}
