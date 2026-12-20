using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The generator as tests drive it after: a frozen NuGet map instead of api.nuget.org, and a fake codeload on
/// 127.0.0.1 serving archives built in memory. No clone is read and no request leaves the machine.
/// </summary>
internal static class Generator
{
    /// <summary>A codeload tarball: a pax global header with the commit, then every file under <c>Repo-sha/</c>.</summary>
    public static byte[] Archive(string repo, string commit, params (string Path, string Text)[] files)
    {
        var top = repo[(repo.IndexOf('/') + 1)..] + "-" + commit;
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            w.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = commit }));
            foreach (var (p, t) in files)
                w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{top}/{p}") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(t)) });
        }
        return ms.ToArray();
    }

    /// <summary>A fake codeload: archives by repository and commit; anything else is a 404.</summary>
    public sealed class Codeload : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, byte[]> _archives = new(StringComparer.Ordinal);

        public required FakeServer Server { get; init; }

        public static async Task<Codeload> StartAsync()
        {
            Codeload? self = null;
            var server = await FakeServer.StartAsync(async ctx =>
            {
                if (!self!._archives.TryGetValue(ctx.Request.Path.Value!, out var bytes))
                {
                    ctx.Response.StatusCode = 404;
                    return;
                }
                await ctx.Response.Body.WriteAsync(bytes);
            });
            self = new Codeload { Server = server };
            return self;
        }

        public Codeload Add(string repo, string commit, params (string Path, string Text)[] files)
        {
            _archives[$"/{repo}/tar.gz/{commit}"] = Archive(repo, commit, files);
            return this;
        }

        public void Remove(string repo, string commit) => _archives.TryRemove($"/{repo}/tar.gz/{commit}", out _);

        public HttpClient Client()
        {
            var http = new HttpClient(ArchiveFetcher.CreateHandler());
            ArchiveFetcher.Configure(http, Server.Base);
            return http;
        }

        public ArchiveFetcher Fetcher(ArchiveLimits? limits = null) => new(Client(), limits ?? new ArchiveLimits());

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    public static FakeTimeProvider Clock() => new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));

    /// <summary>One one-shot's service over <paramref name="store"/>, as <see cref="TableGenCommand"/> builds it.</summary>
    public static ComponentTableService Service(TableStore store, INuGetSource nuget, Codeload codeload, IReadOnlyList<ManifestEntry> manifest,
        TableGenOptions? opts = null, TimeProvider? clock = null, ArchiveLimits? limits = null) =>
        Service(store, nuget, codeload.Fetcher(limits), manifest, opts, clock);

    /// <summary>The same service over any archive fetcher (the launch check's is the real codeload).</summary>
    public static ComponentTableService Service(TableStore store, INuGetSource nuget, ArchiveFetcher fetcher, IReadOnlyList<ManifestEntry> manifest,
        TableGenOptions? opts = null, TimeProvider? clock = null) =>
        new(Options.Create(opts ?? new TableGenOptions { Enabled = true }), nuget, fetcher, clock ?? Clock(),
            NullLogger<ComponentTableService>.Instance)
        {
            Manifest = manifest,
            Store = store,
        };

    /// <summary>
    /// Every library's latest release and every version a pin needs, as the daily driver will run them: the release slot of
    /// each library (core first), then each needed version, again until a pass adds no need and changes no table (at most
    /// 5 passes), so a dependent is built again after its dependency.
    /// </summary>
    public static Task<TableStore> BuildAllAsync(TableStore store, INuGetSource nuget, Codeload codeload, IReadOnlyList<ManifestEntry> manifest,
        TableGenOptions? opts = null, TimeProvider? clock = null) =>
        BuildAllAsync(store, nuget, () => codeload.Fetcher(), manifest, opts, clock);

    public static async Task<TableStore> BuildAllAsync(TableStore store, INuGetSource nuget, Func<ArchiveFetcher> fetcher, IReadOnlyList<ManifestEntry> manifest,
        TableGenOptions? opts = null, TimeProvider? clock = null)
    {
        var needed = new List<(string Repo, string Tag)>();
        string State() => string.Join(";", store.Versions.OrderBy(v => v.Key.Repo, StringComparer.Ordinal).ThenBy(v => v.Key.Tag, StringComparer.Ordinal)
            .Select(v => $"{v.Key.Repo}@{v.Key.Tag}#{v.Value.BuildId}"));
        for (var pass = 0; pass < 5; pass++)
        {
            var before = State();
            var count = needed.Count;
            foreach (var (repo, tag) in needed.ToList().OrderBy(n => n.Repo == ComponentManifest.CoreRepo ? 0 : 1))
            {
                var s = Service(store, nuget, fetcher(), manifest, opts, clock);
                await s.RunSlotAsync(manifest.Single(m => m.Repo == repo), TableSlot.Version, tag, CancellationToken.None);
                needed.AddRange(s.Needs.Where(n => !needed.Contains(n)));
            }
            foreach (var e in manifest.OrderBy(e => e.Repo == ComponentManifest.CoreRepo ? 0 : 1))
            {
                var s = Service(store, nuget, fetcher(), manifest, opts, clock);
                await s.RunSlotAsync(e, TableSlot.Release, null, CancellationToken.None);
                needed.AddRange(s.Needs.Where(n => !needed.Contains(n)));
            }
            if (needed.Count == count && State() == before && pass > 0) break;
        }
        return store;
    }

    /// <summary>The snapshot the server would publish from <paramref name="store"/>.</summary>
    public static ComponentsSnapshot Snapshot(IReadOnlyList<ManifestEntry> manifest, TableStore store, DateTimeOffset? at = null) =>
        SnapshotComposer.Compose(manifest, store, at ?? Clock().GetUtcNow());

    /// <summary>A snapshot source over a fixed snapshot.</summary>
    public sealed class Fixed(ComponentsSnapshot s) : IComponentSnapshotSource
    {
        public ComponentsSnapshot Snapshot => s;
    }
}

internal static class TableStoreTestExtensions
{
    /// <summary>The table of the release the store records for <paramref name="repo"/>, or null.</summary>
    public static ComponentTable? Released(this TableStore s, string repo) =>
        s.Releases.TryGetValue(repo, out var i) && i.Tag is { } t && s.Versions.TryGetValue((repo, t), out var v) ? v : null;
}
