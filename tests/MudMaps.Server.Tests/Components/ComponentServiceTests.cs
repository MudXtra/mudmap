using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>The table runs and the server's reading of them: one fetch per needed version, no rebuild without a new release, failure isolation (design 1.6, security review R2-1, R2-4).</summary>
public sealed class ComponentServiceTests
{
    private const string CoreRelease = "2222222222222222222222222222222222222222";
    private const string CoreNext = "1111111111111111111111111111111111111111";
    private const string ExtRelease = "3333333333333333333333333333333333333333";

    private const string CoreV1 = """
        namespace Core;
        public abstract class CoreBase : Microsoft.AspNetCore.Components.ComponentBase
        {
            [Parameter] public string? Class { get; set; }
        }
        public class CoreButton : CoreBase { [Parameter] public int Size { get; set; } }
        """;

    private static readonly ManifestEntry CoreEntry = new(ComponentManifest.CoreRepo, RepoKind.Library, ["src/Core"], "MIT", ["MudBlazor"]);
    private static readonly ManifestEntry ExtEntry = new("test/Ext", RepoKind.Library, ["src/Ext"], "MIT", ["Test.Ext"]);
    private static readonly ManifestEntry AppEntry = new("test/App", RepoKind.App, [], "MIT", []);
    private static readonly IReadOnlyList<ManifestEntry> Manifest = [CoreEntry, ExtEntry, AppEntry];

    private static readonly (string, string)[] CoreFiles = [("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreV1), ("LICENSE", TestRepo.MitText)];

    private static readonly (string, string)[] ExtFiles =
    [
        ("src/Ext/Ext.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="MudBlazor" Version="1.0.*" /></ItemGroup>""")),
        ("src/Ext/ExtButton.cs", "namespace Ext; public class ExtButton : Core.CoreButton { [Parameter] public bool Glow { get; set; } }"),
        ("LICENSE", TestRepo.MitText),
    ];

    private static NuGetMap Map() => new NuGetMap().With("MudBlazor", CoreEntry.Repo, ("0.9.0", new string('9', 40), true), ("1.0.0", CoreRelease, true))
        .With("Test.Ext", ExtEntry.Repo, ("2.0.0", ExtRelease, true));

    private static async Task<Generator.Codeload> Codeload() =>
        (await Generator.Codeload.StartAsync()).Add(CoreEntry.Repo, CoreRelease, CoreFiles).Add(ExtEntry.Repo, ExtRelease, ExtFiles);

    [Fact]
    public async Task One_archive_is_fetched_per_needed_version_and_an_extension_inherits_from_its_pinned_release()
    {
        await using var codeload = await Codeload();
        var store = await Generator.BuildAllAsync(new TableStore(), Map(), codeload, Manifest);

        var snap = Generator.Snapshot(Manifest, store);
        var core = snap.Repos[CoreEntry.Repo];
        var ext = snap.Repos[ExtEntry.Repo];
        // One archive per version: core 1.0.0, used for core's release table and the extension's pin, and the extension's.
        Assert.Equal([$"/{CoreEntry.Repo}/tar.gz/{CoreRelease}", $"/{ExtEntry.Repo}/tar.gz/{ExtRelease}"], codeload.Server.Requests.Select(r => r.Path).Order(StringComparer.Ordinal));
        Assert.Equal(("1.0.0", CoreRelease), (core.ReleaseTable!.Version, core.ReleaseTable.Commit));
        // Its inherited members come from the pinned core release.
        var button = ext.ReleaseTable!.Components["ExtButton"];
        Assert.Equal(["ExtButton", "CoreButton", "CoreBase"], button.Chain.Select(l => l.Display));
        Assert.Equal(["2.0.0", "1.0.0", "1.0.0"], button.Chain.Select(l => l.Version));
        Assert.Equal("1.0.0", ext.ReleaseTable.Pins["MudBlazor"]);
        Assert.Equal(TableState.Ready, snap.Overall);
        Assert.Equal(0, snap.StaleCount);
        Assert.Equal(TableState.Ready, snap.Repos[AppEntry.Repo].State);
        Assert.Null(snap.Repos[AppEntry.Repo].Release);
    }

    [Fact]
    public async Task Nothing_is_fetched_or_rebuilt_until_a_release_moves_and_then_only_that_table_and_its_dependents()
    {
        await using var codeload = await Codeload();
        var map = Map();
        var store = await Generator.BuildAllAsync(new TableStore(), map, codeload, Manifest);
        var before = Generator.Snapshot(Manifest, store);

        await Generator.BuildAllAsync(store, map, codeload, Manifest);
        var same = Generator.Snapshot(Manifest, store);
        Assert.Equal(2, codeload.Server.Requests.Count);
        Assert.Same(before.Repos[CoreEntry.Repo].ReleaseTable, same.Repos[CoreEntry.Repo].ReleaseTable);
        Assert.Same(before.Repos[ExtEntry.Repo].ReleaseTable, same.Repos[ExtEntry.Repo].ReleaseTable);

        // Core 1.0.1 is released with one parameter more: core's table is built, and the extension's 1.0.* pin follows it.
        map.With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true), ("1.0.1", CoreNext, true));
        codeload.Add(CoreEntry.Repo, CoreNext, ("src/Core/Core.csproj", TestRepo.Csproj()),
            ("src/Core/Base.cs", CoreV1.Replace("[Parameter] public int Size", "[Parameter] public int Elevation { get; set; } [Parameter] public int Size", StringComparison.Ordinal)),
            ("LICENSE", TestRepo.MitText));
        await Generator.BuildAllAsync(store, map, codeload, Manifest);
        var moved = Generator.Snapshot(Manifest, store);

        Assert.Equal(CoreNext, moved.Repos[CoreEntry.Repo].ReleaseTable!.Commit);
        Assert.Equal("1.0.1", moved.Repos[ExtEntry.Repo].ReleaseTable!.Pins["MudBlazor"]);
        Assert.Contains(moved.Repos[ExtEntry.Repo].ReleaseTable!.Components["ExtButton"].Parameters, p => p.Property.Name == "Elevation");
        Assert.Equal(4, codeload.Server.Requests.Count);
    }

    [Fact]
    public async Task With_archive_fetch_off_no_table_is_built_and_it_is_reported_not_guessed()
    {
        await using var codeload = await Codeload();
        var store = await Generator.BuildAllAsync(new TableStore(), Map(), codeload, Manifest, new TableGenOptions { Enabled = true, ArchiveFetchEnabled = false });

        var snap = Generator.Snapshot(Manifest, store);
        var core = snap.Repos[CoreEntry.Repo];
        Assert.Empty(codeload.Server.Requests);
        Assert.Null(core.ReleaseTable);
        Assert.Equal("archive fetch is off", core.ReleaseProblem);
        Assert.Equal(TableState.Failed, core.State);
        Assert.Equal(TableState.Failed, snap.Repos[ExtEntry.Repo].State);
        Assert.Equal(TableState.Failed, snap.Overall);
    }

    [Fact]
    public async Task Reading_the_tables_never_reaches_nuget_or_codeload_whatever_their_state()
    {
        await using var codeload = await Codeload();
        var map = Map();
        var tables = new ComponentTables();

        // Before any build: nothing to read, nothing fetched.
        Assert.Null(tables.Table(CoreEntry.Repo));
        Assert.Empty(codeload.Server.Requests);

        var store = await Generator.BuildAllAsync(new TableStore(), map, codeload, Manifest);
        tables.Publish(Generator.Snapshot(Manifest, store));
        var (nu, cl) = (map.Calls.Count, codeload.Server.Requests.Count);
        for (var i = 0; i < 1000; i++)
        {
            _ = tables.Table(CoreEntry.Repo)!.Components["CoreButton"];
            _ = tables.Table(ExtEntry.Repo)!.Components["ExtButton"];
            _ = tables.Snapshot.Overall;
        }

        Assert.Equal((nu, cl), (map.Calls.Count, codeload.Server.Requests.Count));
    }

    [Fact]
    public async Task The_frozen_nuget_map_is_selected_only_through_the_test_hook_and_no_argument_names_one()
    {
        // No argument selects a map, a clone root or a branch: each is a usage error and nothing is written.
        var dir = TestTables.NewFolder("mudmaps-cli-");
        foreach (var args in new[]
                 {
                     new[] { "table", "--out", dir, "--repo", CoreEntry.Repo, "--slot", "release", "--nuget-map", "/tmp/x.json" },
                     ["table", "--out", dir, "--repo", CoreEntry.Repo, "--slot", "release", "--release-map", "/tmp/x.json"],
                     ["table", "--out", dir, "--repo", CoreEntry.Repo, "--slot", "release", "--repos-root", "/tmp"],
                     ["table", "--out", dir, "--repo", CoreEntry.Repo, "--slot", "branch"],
                 })
        {
            var err = new StringWriter();
            Assert.Equal(TableGenCommand.Usage, await TableGenCommand.RunAsync(args, TextWriter.Null, err, CancellationToken.None, Manifest));
        }
        Assert.Empty(Directory.EnumerateFiles(dir, "*.api.json"));

        // Through the hook, a run reads the map and the fake codeload only.
        await using var codeload = await Codeload();
        var map = Map();
        TableGenCommand.NuGetSourceForTests.Value = map;
        TableGenCommand.CodeloadForTests.Value = codeload.Client();
        try
        {
            Assert.Equal(TableGenCommand.Ok, await TableGenCommand.RunAsync(["table", "--out", dir, "--repo", CoreEntry.Repo, "--slot", "release"],
                TextWriter.Null, TextWriter.Null, CancellationToken.None, Manifest));
        }
        finally
        {
            TableGenCommand.NuGetSourceForTests.Value = null;
            TableGenCommand.CodeloadForTests.Value = null;
        }
        Assert.Contains("commit MudBlazor 1.0.0", map.Calls);
        Assert.True(File.Exists(Path.Combine(dir, "MudBlazor.MudBlazor@1.0.0.api.json")));
    }

    [Fact]
    public async Task Public_requests_cause_no_nuget_or_codeload_call_and_graph_tools_answer_beside_hostile_sources()
    {
        // security review C2 and cross-review, after and 02408: the server only loads table files. The
        // generator's one-shot commands build core's release table from an archive carrying every hostile fixture into a
        // table directory; the server loads it, and public requests cause no NuGet or codeload call (it has no such client).
        await using var codeload = await Generator.Codeload.StartAsync();
        var map = new NuGetMap().With("MudBlazor", ComponentManifest.CoreRepo, ("9.14.0", CoreRelease, true));
        var tableDir = TestTables.NewFolder("mudmaps-tables-");
        await using var h = new ResearchHarness(
            new Dictionary<string, string?>
            {
                ["Maps:Components:Enabled"] = "true",
                ["Maps:Components:TableDirectory"] = TestTables.Root(tableDir),
                ["Maps:Components:LoadIntervalSeconds"] = "1",
                ["Maps:Research:ProbeTimeoutSeconds"] = "30",
            });
        // MudBlazor's release archive carries the core sources plus every hostile fixture.
        codeload.Add(ComponentManifest.CoreRepo, CoreRelease, [("src/MudBlazor/MudBlazor.csproj", TestRepo.Csproj()), ("src/MudBlazor/Base.cs", CoreV1),
            ("LICENSE", TestRepo.MitText), .. HostileSourceTests.Fixtures().Select(f => ("src/MudBlazor/" + (string)f[0], (string)f[1]))]);
        var err = new StringWriter();
        TableGenCommand.NuGetSourceForTests.Value = map;
        TableGenCommand.CodeloadForTests.Value = codeload.Client();
        try
        {
            Assert.Equal(0, await TableGenCommand.RunAsync(["table", "--out", tableDir, "--repo", ComponentManifest.CoreRepo, "--slot", "release",
                "--file-timeout-seconds", "300"], TextWriter.Null, err, CancellationToken.None));
        }
        finally
        {
            TableGenCommand.NuGetSourceForTests.Value = null;
            TableGenCommand.CodeloadForTests.Value = null;
        }
        Assert.Equal(0, await TableGenCommand.RunAsync(["index", "--out", tableDir], TextWriter.Null, err, CancellationToken.None));
        var client = h.Client("203.0.113.200");
        await h.WaitReadyAsync(60);
        var tables = h.App.Services.GetRequiredService<ComponentTables>();
        await ResearchHarness.WaitUntilAsync(() => tables.Snapshot.Repos.GetValueOrDefault(ComponentManifest.CoreRepo)?.ReleaseTable is not null, 120,
            "core release table never loaded");

        var branch = tables.Snapshot.Repos[ComponentManifest.CoreRepo].ReleaseTable!;
        var failures = string.Join("; ", branch.Failures.Select(f => $"{f.File}: {f.Reason}"));
        Assert.True(branch.Components.ContainsKey("CoreButton"), $"components: {string.Join(", ", branch.Components.Keys)}; failures: {failures}");
        var hostile = HostileSourceTests.Fixtures().Select(f => "src/MudBlazor/" + (string)f[0]).ToHashSet();
        Assert.True(branch.Failures.All(f => hostile.Contains(f.File)), $"a good file failed: {failures}");
        Assert.True(branch.Failures.Count >= 3, failures);

        var (nu, cl) = (map.Calls.Count, codeload.Server.Requests.Count);
        for (var i = 0; i < 5; i++)
        {
            await Ok(await client.GetAsync("/api/health"), "/api/health");
            await Ok(await client.GetAsync("/api/v1/tools"), "/api/v1/tools");
            Answers(await GatewayTests.Post(client, "/mcp", GatewayTests.Call("query_graph", """{"question":"how"}""")), "query_graph", null);
            Answers(await GatewayTests.Post(client, "/mcp", GatewayTests.Call("component_api", """{"component":"CoreButton"}""")), "component_api", "CoreButton");
            Answers(await GatewayTests.Post(client, "/mcp", GatewayTests.Call("list_components", """{"query":"Core"}""")), "list_components", "CoreButton");
            var (rs, rb, _) = await GatewayTests.Post(client, "/api/research", """{"tool":"graph_stats"}""");
            Assert.True(rs == HttpStatusCode.OK, $"graph_stats: {(int)rs} {rb?.ToJsonString()}\n{Diag()}");
        }
        var newNuGet = map.Calls.Skip(nu).ToList();
        var newCodeload = codeload.Server.Requests.Skip(cl).Select(r => r.Path).ToList();
        Assert.True(newNuGet.Count == 0, $"NuGet calls during public requests: {string.Join(", ", newNuGet)}");
        Assert.True(newCodeload.Count == 0, $"codeload calls during public requests: {string.Join(", ", newCodeload)}");
        Assert.False(h.App.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);

        // On a failure the host's last log lines and the graph child's last events are kept, so the cause is in the output.
        string Diag() =>
            "log:\n" + string.Join("\n", h.Logs.All.Split('\n').Where(l => !l.Contains("request body size limit", StringComparison.Ordinal)).TakeLast(40)) +
            "\nchild:\n" + string.Join("\n", h.Events().TakeLast(15).Select(e => e.ToJsonString()));

        static async Task Ok(HttpResponseMessage r, string what) =>
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{what}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");

        void Answers((HttpStatusCode Status, JsonObject? Body, HttpResponseMessage _) r, string tool, string? contains)
        {
            var shown = $"{tool}: {(int)r.Status} {r.Body?.ToJsonString()}\n{Diag()}";
            Assert.True(r.Status == HttpStatusCode.OK, shown);
            var result = r.Body?["result"] as JsonObject;
            Assert.True(result is not null, shown);
            Assert.True(result!["isError"]?.GetValue<bool>() != true, shown);
            var text = result["content"]?[0]?["text"]?.GetValue<string>();
            Assert.True(text is not null, shown);
            if (contains is not null) Assert.True(text!.Contains(contains, StringComparison.Ordinal), shown);
        }
    }

    private sealed class ThrowingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("clock failure");
    }

    [Fact]
    public async Task A_loader_that_throws_leaves_the_host_running()
    {
        var tableDir = TestTables.NewFolder("mudmaps-tables-");
        await using var h = new ResearchHarness(
            // A 1-second probe deadline (the harness default) can restart the graph child under load, and the request
            // then meets a closed port (502, seen in's loaded run); this test is about the loader.
            new Dictionary<string, string?>
            {
                ["Maps:Components:Enabled"] = "true",
                ["Maps:Components:TableDirectory"] = TestTables.Root(tableDir),
                ["Maps:Research:ProbeTimeoutSeconds"] = "30",
            },
            services: s => s.AddSingleton(sp => new TableFileLoader(
                sp.GetRequiredService<IOptions<ComponentOptions>>(),
                sp.GetRequiredService<ComponentTables>(), new ThrowingClock(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TableFileLoader>>())));
        var client = h.Client("203.0.113.201");
        await h.WaitReadyAsync();
        await ResearchHarness.WaitUntilAsync(() => h.Logs.Has(Microsoft.Extensions.Logging.LogLevel.Error, "Component table"), 20, "loader never failed");

        await Task.Delay(500);
        Assert.False(h.App.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
        var (status, body, _) = await GatewayTests.Post(client, "/mcp", GatewayTests.Call("query_graph", """{"question":"how"}"""));
        Assert.True(status == HttpStatusCode.OK, $"query_graph: {(int)status} {body?.ToJsonString()}");
        // The failure is logged as fixed text with the exception's type, never its message.
        Assert.DoesNotContain("clock failure", h.Logs.All, StringComparison.Ordinal);
    }
}
