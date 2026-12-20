using System.Text.Json.Nodes;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// security review A2: base classes in no mapped repository come from the reviewed data file. Driven through the daily
/// table runs: a library that pins a recorded package resolves through it, never fetches it, and never lists it; a pin
/// off the recorded version labels the dependent; a class of a recorded package that is not a component makes its
/// subclass "not a component". MyNihongo/MudBlazor.Markdown is a manifest library now (security review L-6): a pin on it
/// resolves through its own release table, which is fetched like any mapped repository's, and it is listed.
/// </summary>
public sealed partial class ComponentRecoveryTests
{
    private const string ExtRelease = "7777777777777777777777777777777777777777";
    private const string MdRelease = "9999999999999999999999999999999999999999";
    private static readonly ManifestEntry ExtEntry = new("test/Ext", RepoKind.Library, ["src/Ext"], "MIT", ["Test.Ext"]);
    private static readonly ManifestEntry MdEntry = ComponentManifest.Default.Single(e => e.Repo == "MyNihongo/MudBlazor.Markdown");

    private static string ExtCsproj(string markdown, string auralize = "3.0.7") => TestRepo.Csproj(extra: $"""
        <ItemGroup>
          <PackageReference Include="MudBlazor.Markdown" Version="{markdown}" />
          <PackageReference Include="AuralizeBlazor" Version="{auralize}" />
          <PackageReference Include="BlazorJS" Version="2.3.0" />
        </ItemGroup>
        """);

    private const string ExtSource = """
        namespace Ext;
        public class ExtMarkdown : MudBlazor.MudMarkdown { [Parameter] public int Extra { get; set; } }
        public class ExtTrack : AuralizeBlazor.AuralizerTrack { }
        public class ExtAudio : AuralizeBlazor.Auralizer { [Parameter] public int Loud { get; set; } }
        """;

    private const string MdSource = """
        namespace MudBlazor;
        public class MudMarkdown : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public string Value { get; set; } = ""; [Parameter] public bool Pretty { get; set; } }
        internal sealed class MudTableOfContents : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public string Hidden { get; set; } = ""; }
        """;

    /// <summary>The Markdown repository as a mapped library: its release 9.12.0 on NuGet and its archive by sha.</summary>
    private static void AddMarkdown(Rig rig)
    {
        (string, string)[] files = [("src/MudBlazor.Markdown/MudBlazor.Markdown.csproj", TestRepo.Csproj()), ("src/MudBlazor.Markdown/MudMarkdown.cs", MdSource), ("LICENSE", TestRepo.MitText)];
        rig.Map.With("MudBlazor.Markdown", MdEntry.Repo, ("9.12.0", MdRelease, true));
        rig.Codeload.Add(MdEntry.Repo, MdRelease, files);
    }

    /// <summary>The extension under test: its release 1.0.0 on NuGet, with this project file.</summary>
    private static void AddExt(Rig rig, string csproj)
    {
        rig.Map.With("Test.Ext", ExtEntry.Repo, ("1.0.0", ExtRelease, true));
        rig.Codeload.Add(ExtEntry.Repo, ExtRelease, ("src/Ext/Ext.csproj", csproj), ("src/Ext/Ext.cs", ExtSource), ("LICENSE", TestRepo.MitText));
    }

    private static async Task<Rig> StartExt(string csproj)
    {
        var rig = await Start([CoreEntry, ExtEntry, MdEntry]);
        AddExt(rig, csproj);
        AddMarkdown(rig);
        await rig.RunAsync();
        return rig;
    }

    private static ComponentAnswer AskExt(ComponentTools tools, string json) => tools.Run(ComponentTools.ApiTool, JsonNode.Parse(json)!.AsObject());

    [Fact]
    public void The_committed_external_base_data_parses_and_its_tables_have_no_components_of_their_own()
    {
        var packages = ExternalBases.Packages;
        Assert.Equal(["AuralizeBlazor", "AuralizeBlazor", "BlazorJS"], packages.Select(p => p.Id).Order(StringComparer.Ordinal));
        // MudBlazor.Markdown is published by a manifest library now (security review L-5): the data does not answer for it.
        Assert.Null(ExternalBases.Find("mudblazor.markdown"));
        // AuralizeBlazor is recorded at two versions: 3.0.7 (the frozen launch map's fgilde 9.14.x pins it) and 3.0.8 (fgilde 9.15.0).
        Assert.Equal(["3.0.8", "3.0.7"], ExternalBases.Versions("auralizeblazor").Select(p => p.Version));
        Assert.Equal("3.0.8", ExternalBases.Find("auralizeblazor")!.Version);
        var md = ExternalBases.Versions("auralizeblazor").Single(p => p.Version == "3.0.7");
        Assert.Equal(("3.0.7", "fgilde/AuralizeBlazor", "4f3896b2eab1dfe0b8d4786649399b6c4a13c110", "MIT"), (md.Version, md.Repo, md.Commit, md.License));
        var newer = ExternalBases.Versions("auralizeblazor").Single(p => p.Version == "3.0.8");
        Assert.Equal(("fgilde/AuralizeBlazor", "42e13386780fb3156908733aaafe305eca8186df", "MIT"), (newer.Repo, newer.Commit, newer.License));
        Assert.Equal(88, md.Sha512.Length);
        Assert.Equal(88, newer.Sha512.Length);
        Assert.All(packages, p => Assert.Empty(p.Table.Components));
        // Names, types and flags only: no prose anywhere.
        Assert.All(packages.SelectMany(p => p.Table.Types.Values), t =>
        {
            Assert.Null(t.Doc);
            Assert.All(t.Properties, x => { Assert.Null(x.Doc); Assert.Null(x.Default); Assert.Null(x.Obsolete?.Message); });
            Assert.All(t.Methods, x => Assert.Null(x.Doc));
        });
        Assert.True(ExternalBases.PinIsRecorded(md, "3.0.7"));
        Assert.True(ExternalBases.PinIsRecorded(md, "[3.0.7]"));
        Assert.False(ExternalBases.PinIsRecorded(md, "3.0.8"));
        Assert.True(ExternalBases.PinIsRecorded(newer, "3.0.8"));
        Assert.False(ExternalBases.PinIsRecorded(md, "[3.0.7,)"));
    }

    /// <summary>security review L-5 (B-4 extended to package ids): no recorded package is one a manifest library publishes,
    /// so <see cref="ExternalBases.Find"/> can never answer for a mapped package.</summary>
    [Fact]
    public void No_recorded_package_is_a_package_a_manifest_library_publishes()
    {
        Assert.Empty(RecordedAndPublished(ExternalBases.Packages.Select(p => p.Id), ComponentManifest.Default));
    }

    [Fact]
    public void A_recorded_package_that_a_manifest_library_publishes_fails_the_check()
    {
        // Planted: the data as it was before this library was listed, against today's manifest.
        Assert.Equal(["MudBlazor.Markdown"], RecordedAndPublished(["AuralizeBlazor", "BlazorJS", "MudBlazor.Markdown"], ComponentManifest.Default));
        Assert.Equal(["BlazorJS"], RecordedAndPublished(ExternalBases.Packages.Select(p => p.Id),
            [.. ComponentManifest.Default, new("someone/Js", RepoKind.Library, ["src"], "MIT", ["blazorjs"])]));
    }

    internal static List<string> RecordedAndPublished(IEnumerable<string> recorded, IEnumerable<ManifestEntry> manifest) =>
        recorded.Where(id => manifest.Any(e => e.Packages.Contains(id, StringComparer.OrdinalIgnoreCase))).Order(StringComparer.Ordinal).ToList();

    [Theory]
    [InlineData("""{"schema":2,"packages":[]}""")]
    [InlineData("""{"schema":1,"packages":[{"id":"A","version":"1.0.0","sha512":"x","repository":"https://github.com/a/b","commit":"0000000000000000000000000000000000000000","license":"MIT","types":[]}]}""")]
    [InlineData("""{"schema":1,"packages":[{"id":"A","version":"1.0.0","sha512":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==","repository":"https://evil.example/a/b","commit":"0000000000000000000000000000000000000000","license":"MIT","types":[]}]}""")]
    [InlineData("""{"schema":1,"packages":[{"id":"A","version":"1.0.0","sha512":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==","repository":"https://github.com/a/b","commit":"main","license":"MIT","types":[]}]}""")]
    public void A_data_file_that_does_not_match_the_schema_is_refused(string raw) =>
        Assert.ThrowsAny<Exception>(() => ExternalBases.Parse(raw));

    // ---------------- security review R-1: a malformed member is refused, never dropped ----------------

    private static string WithTypes(string types) =>
        $$"""{"schema":1,"packages":[{"id":"A","version":"1.0.0","sha512":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==","repository":"https://github.com/a/b","commit":"0000000000000000000000000000000000000000","license":"MIT","types":[{{types}}]}]}""";

    private static string TypeJson(string name = "T", string ns = "A.B", string props = "", string methods = "") =>
        $$"""{"name":"{{name}}","namespace":"{{ns}}","typeParams":[],"abstract":false,"base":null,"properties":[{{props}}],"methods":[{{methods}}]}""";

    private static string Prop(string name) =>
        $$"""{"name":"{{name}}","type":"int","parameter":true,"cascading":false,"captureUnmatched":false,"editorRequired":false,"public":true,"obsolete":false}""";

    public static TheoryData<string, string, string> Malformed() => new()
    {
        { "a property named a b", WithTypes(TypeJson(props: Prop("a b"))), "external-bases.json: bad member name" },
        { "a method named a b", WithTypes(TypeJson(methods: """{"name":"a b","signature":"void a b()","obsolete":false}""")), "external-bases.json: bad member name" },
        { "a namespace A..B", WithTypes(TypeJson(ns: "A..B")), "external-bases.json: bad namespace" },
        { "two types with the same key", WithTypes(TypeJson() + "," + TypeJson()), "external-bases.json: a type is recorded twice" },
        { "a withheld type name", WithTypes(TypeJson(name: "ghp_abcdefghijklmnop")), "external-bases.json: bad type name" },
        { "513 members", WithTypes(TypeJson(props: string.Join(",", Enumerable.Range(0, 513).Select(i => Prop($"P{i}"))))), "external-bases.json: too many members" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void R1_a_data_file_member_the_parser_would_have_to_adjust_is_refused_with_a_fixed_message(string name, string raw, string message)
    {
        var e = Assert.Throws<InvalidDataException>(() => ExternalBases.Parse(raw));
        Assert.True(e.Message == message, $"{name}: {e.Message}");
    }

    // ---------------- cross-review K-2: a base, a property type or a signature is refused, never adjusted ----------------

    private static string Typed(string baseJson = "null", string type = "\"int\"", string signature = "\"void M()\"") =>
        $$"""{"name":"T","namespace":"A.B","typeParams":[],"abstract":false,"base":{{baseJson}},"properties":[{"name":"P","type":{{type}},"parameter":true,"cascading":false,"captureUnmatched":false,"editorRequired":false,"public":true,"obsolete":false}],"methods":[{"name":"M","signature":{{signature}},"obsolete":false}]}""";

    public static TheoryData<string, string, string> MalformedFields() => new()
    {
        { "an empty base", WithTypes(Typed(baseJson: "\"\"")), "external-bases.json: bad base" },
        { "a base with a line break", WithTypes(Typed(baseJson: "\"Mud\\nBase\"")), "external-bases.json: bad base" },
        { "a base with a zero-width space", WithTypes(Typed(baseJson: "\"Mud\\u200BBase\"")), "external-bases.json: bad base" },
        { "a base over the cap", WithTypes(Typed(baseJson: "\"" + new string('B', 4096) + "\"")), "external-bases.json: bad base" },
        { "a withheld base", WithTypes(Typed(baseJson: "\"ghp_abcdefghijklmnop\"")), "external-bases.json: bad base" },
        { "a null property type", WithTypes(Typed(type: "null")), "external-bases.json: bad member type" },
        { "an empty property type", WithTypes(Typed(type: "\"\"")), "external-bases.json: bad member type" },
        { "a property type with two spaces", WithTypes(Typed(type: "\"List<int,  int>\"")), "external-bases.json: bad member type" },
        { "a property type with a tab", WithTypes(Typed(type: "\"int\\t\"")), "external-bases.json: bad member type" },
        { "a null signature", WithTypes(Typed(signature: "null")), "external-bases.json: bad signature" },
        { "an empty signature", WithTypes(Typed(signature: "\"\"")), "external-bases.json: bad signature" },
        { "a signature with a bidi control", WithTypes(Typed(signature: "\"void \\u202EM()\"")), "external-bases.json: bad signature" },
        { "a signature over the cap", WithTypes(Typed(signature: "\"void M(" + new string('x', 4096) + ")\"")), "external-bases.json: bad signature" },
    };

    [Theory]
    [MemberData(nameof(MalformedFields))]
    public void K2_a_base_type_or_signature_the_parser_would_have_to_adjust_is_refused_with_a_fixed_message(string name, string raw, string message)
    {
        var e = Assert.Throws<InvalidDataException>(() => ExternalBases.Parse(raw));
        Assert.True(e.Message == message, $"{name}: {e.Message}");
    }

    [Fact]
    public void K2_control_a_null_base_and_exact_fields_parse_as_recorded()
    {
        var t = ExternalBases.Parse(WithTypes(Typed(baseJson: "\"MudBase<T>\"", type: "\"List<int>\"", signature: "\"Task M(int x, string y)\""))).Single().Table.Types["A.B.T"];
        Assert.Equal("MudBase<T>", t.BaseType);
        Assert.Equal("List<int>", t.Properties.Single().Type);
        Assert.Equal("Task M(int x, string y)", t.Methods.Single().Signature);
        Assert.Null(ExternalBases.Parse(WithTypes(Typed())).Single().Table.Types["A.B.T"].BaseType);
    }

    [Fact]
    public void R1_control_a_well_formed_file_with_512_members_parses_whole()
    {
        var p = ExternalBases.Parse(WithTypes(TypeJson(props: string.Join(",", Enumerable.Range(0, 512).Select(i => Prop($"P{i}")))))).Single();
        Assert.Equal(512, p.Table.Types["A.B.T"].Properties.Count);
    }

    [Fact]
    public async Task A_pin_on_a_recorded_package_resolves_through_the_data_without_fetching_or_listing_it()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0"));
        var tools = rig.Tools;

        Assert.Equal(TableState.Ready, rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.State);
        var audio = AskExt(tools, """{"component":"ExtAudio","repo":"test/Ext"}""");
        Assert.False(audio.IsError, audio.Text);
        Assert.Contains("AuralizeBlazor 3.0.7", audio.Text, StringComparison.Ordinal);
        // The origin of what it inherits from a recorded package says the version is the package's (security review R-2).
        Assert.Contains("\nfrom Auralizer · fgilde/AuralizeBlazor, package 3.0.7 (", audio.Text, StringComparison.Ordinal);
        Assert.Contains("Loud · int", audio.Text, StringComparison.Ordinal);
        // AuralizerTrack is no component: its subclass is not one, and the answer says so.
        var track = AskExt(tools, """{"component":"ExtTrack"}""");
        Assert.Contains("ExtTrack is not a component in", track.Text, StringComparison.Ordinal);

        // Never fetched, never asked about: no call names AuralizeBlazor or BlazorJS.
        Assert.DoesNotContain(rig.Map.Calls, c => c.Contains("Auralize", StringComparison.OrdinalIgnoreCase) || c.Contains("BlazorJS", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(rig.Codeload.Server.Requests, r => r.Path.Contains("Auralize", StringComparison.OrdinalIgnoreCase) || r.Path.Contains("BlazorJS", StringComparison.OrdinalIgnoreCase));
        // Never listed: not a repository of the snapshot, and repo= answers as for any unknown repository.
        Assert.DoesNotContain(rig.Snapshot.Repos.Keys, k => k.Contains("Auralize", StringComparison.Ordinal) || k.Contains("BlazorJS", StringComparison.Ordinal));
        var list = tools.Run(ComponentTools.ListTool, new JsonObject());
        Assert.DoesNotContain("fgilde/AuralizeBlazor", list.Text, StringComparison.Ordinal);
        var unknown = tools.Run(ComponentTools.ListTool, new JsonObject { ["repo"] = "nobody/Nothing" }).Text.Replace("nobody/Nothing", "R", StringComparison.Ordinal);
        foreach (var repo in new[] { "fgilde/AuralizeBlazor", "fgilde/auralizeblazor", "fgilde/BlazorJS" })
            Assert.Equal(unknown, tools.Run(ComponentTools.ListTool, new JsonObject { ["repo"] = repo }).Text.Replace(repo, "R", StringComparison.Ordinal));
    }

    /// <summary>security review L-6 and L-8: a pin on MudBlazor.Markdown resolves through the mapped release table, which
    /// is fetched as for any mapped repository, and the library is listed.</summary>
    [Fact]
    public async Task A_pin_on_the_markdown_package_resolves_through_its_mapped_release_table_and_the_library_is_listed()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0"));
        var tools = rig.Tools;

        Assert.Equal(TableState.Ready, rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.State);
        var md = AskExt(tools, """{"component":"ExtMarkdown","repo":"test/Ext"}""");
        Assert.False(md.IsError, md.Text);
        Assert.Contains("ExtMarkdown · namespace Ext · base MudMarkdown → ComponentBase", md.Text, StringComparison.Ordinal);
        // The pins line, the inherited group and the member answer in the mapped form (L-8): its NuGet version, no ", package".
        Assert.Contains("inherited members from MudBlazor.Markdown 9.12.0", md.Text, StringComparison.Ordinal);
        Assert.Contains("\nfrom MudMarkdown · MyNihongo/MudBlazor.Markdown 9.12.0 (2):", md.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(", package", md.Text, StringComparison.Ordinal);
        Assert.Contains("declared on MudMarkdown · MyNihongo/MudBlazor.Markdown 9.12.0",
            AskExt(tools, """{"component":"ExtMarkdown","repo":"test/Ext","member":"Value"}""").Text, StringComparison.Ordinal);
        Assert.Contains("Value · string", md.Text, StringComparison.Ordinal);
        Assert.Contains("Extra · int", md.Text, StringComparison.Ordinal);

        // Its calls are the ordinary NuGet check and one archive by sha, without an auth header on codeload.
        Assert.Contains("commit MudBlazor.Markdown 9.12.0", rig.Map.Calls);
        var archives = rig.Codeload.Server.Requests.Where(r => r.Path.Contains("MudBlazor.Markdown", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal([$"/{MdEntry.Repo}/tar.gz/{MdRelease}"], archives.Select(r => r.Path));
        Assert.All(archives, r => Assert.False(r.Headers.ContainsKey("Authorization")));

        // Listed: a repository of the snapshot, in list_components, and known to repo= in its exact spelling; other
        // spellings answer as they do for every repository, MudBlazor core included (repo= is exact).
        Assert.Contains(MdEntry.Repo, rig.Snapshot.Repos.Keys);
        Assert.Contains("MyNihongo/MudBlazor.Markdown", tools.Run(ComponentTools.ListTool, new JsonObject()).Text, StringComparison.Ordinal);
        var own = tools.Run(ComponentTools.ListTool, new JsonObject { ["repo"] = MdEntry.Repo });
        Assert.False(own.IsError, own.Text);
        Assert.Contains("MudMarkdown", own.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("MudTableOfContents", own.Text, StringComparison.Ordinal);
        var api = AskExt(tools, """{"component":"MudMarkdown","repo":"MyNihongo/MudBlazor.Markdown"}""");
        Assert.False(api.IsError, api.Text);
        Assert.Contains("MyNihongo/MudBlazor.Markdown", api.Text.Split('\n').First(l => l.StartsWith("MudMarkdown", StringComparison.Ordinal) || l.Contains(" · ", StringComparison.Ordinal)), StringComparison.Ordinal);
        foreach (var (spelling, core) in new[] { ("mynihongo/mudblazor.markdown", "mudblazor/mudblazor"), ("MyNihongo/MudBlazor.Markdown/", "MudBlazor/MudBlazor/") })
            Assert.Equal(tools.Run(ComponentTools.ListTool, new JsonObject { ["repo"] = core }).Text.Replace(core, "R", StringComparison.Ordinal),
                tools.Run(ComponentTools.ListTool, new JsonObject { ["repo"] = spelling }).Text.Replace(spelling, "R", StringComparison.Ordinal));
    }

    /// <summary>security review L-1 certainty and L-6 (:147 in the mapped form): a pin with no matching NuGet version of the
    /// mapped library leaves the dependent not Ready, its inherited members uncertain.</summary>
    [Fact]
    public async Task A_markdown_pin_with_no_matching_version_leaves_the_dependent_not_ready()
    {
        await using var rig = await StartExt(ExtCsproj("9.13.0"));
        var tools = rig.Tools;

        Assert.NotEqual(TableState.Ready, rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!.State);
        var md = AskExt(tools, """{"component":"ExtMarkdown","repo":"test/Ext"}""");
        Assert.True(md.Text.Contains("UNAVAILABLE", StringComparison.Ordinal) || md.Text.Contains("PARTIAL", StringComparison.Ordinal), md.Text);
        // Not a table to be certain on: a member it does not have is not a categorical not-found.
        var member = AskExt(tools, """{"component":"ExtMarkdown","repo":"test/Ext","member":"Nope"}""");
        Assert.DoesNotContain("Nope is not a parameter, event or method of", member.Text, StringComparison.Ordinal);
        Assert.StartsWith("UNAVAILABLE: ", member.Text, StringComparison.Ordinal);
    }

    // ---------------- A moved pin on a recorded package is not a partial state (mm-external-pins) ----------------

    /// <summary>A pin that is not a recorded version of a recorded package: the table is Ready, with no "not complete" line,
    /// and a second ensure at the same commit and pins keeps the same build.</summary>
    [Fact]
    public async Task A_pin_at_an_unrecorded_version_of_a_recorded_package_builds_ready_and_a_second_ensure_keeps_the_build()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));

        var table = rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.Equal(TableState.Ready, table.State);
        Assert.DoesNotContain(table.Problems, p => p.Contains("not complete", StringComparison.Ordinal));
        Assert.Empty(table.Problems);

        var build = table.BuildId;
        await rig.RunAsync();
        var again = rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.Equal(TableState.Ready, again.State);
        Assert.Equal(build, again.BuildId);
    }

    /// <summary>The members of a component on the moved chain are labelled and its not-found is not categorical; a component
    /// of the same table off that chain answers as before, and health does not count the table.</summary>
    [Fact]
    public async Task A_component_on_a_moved_chain_is_labelled_and_one_off_the_chain_answers_categorically()
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: "3.0.9"));
        var tools = rig.Tools;
        const string stale = "STALE: the members ExtAudio inherits from AuralizeBlazor are recorded from 3.0.8; this release pins 3.0.9.";

        var audio = AskExt(tools, """{"component":"ExtAudio","repo":"test/Ext"}""");
        Assert.False(audio.IsError, audio.Text);
        Assert.StartsWith(stale, audio.Text, StringComparison.Ordinal);
        Assert.Contains("Loud · int", audio.Text, StringComparison.Ordinal);

        // The name-only question and the member answer pick the component the same way.
        Assert.StartsWith(stale, AskExt(tools, """{"component":"ExtAudio"}""").Text, StringComparison.Ordinal);
        var found = AskExt(tools, """{"component":"ExtAudio","repo":"test/Ext","member":"Loud"}""");
        Assert.False(found.IsError, found.Text);
        Assert.StartsWith(stale, found.Text, StringComparison.Ordinal);

        var missing = AskExt(tools, """{"component":"ExtAudio","repo":"test/Ext","member":"Nope"}""");
        Assert.True(missing.IsError, missing.Text);
        Assert.Contains(stale, missing.Text, StringComparison.Ordinal);
        Assert.Contains("not a confirmed not-found", missing.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Nope is not a parameter, event or method of", missing.Text, StringComparison.Ordinal);

        // Same table, other chain (MudBlazor.Markdown is pinned exactly): no label, a categorical not-found.
        var md = AskExt(tools, """{"component":"ExtMarkdown","repo":"test/Ext"}""");
        Assert.DoesNotContain("STALE", md.Text, StringComparison.Ordinal);
        var mdMissing = AskExt(tools, """{"component":"ExtMarkdown","repo":"test/Ext","member":"Nope"}""");
        Assert.DoesNotContain("STALE", mdMissing.Text, StringComparison.Ordinal);
        Assert.Contains("Nope is not a parameter, event or method of ExtMarkdown", mdMissing.Text, StringComparison.Ordinal);

        // Health: ready, nothing stale.
        Assert.Equal(("ready", 0, 0), ComponentHealth.Read(rig, new ComponentOptions { Enabled = true }));
    }

    [Theory]
    [InlineData("3.0.7")]
    [InlineData("3.0.8")]
    public async Task A_pin_at_either_recorded_version_is_ready_with_no_label_on_any_component(string pin)
    {
        await using var rig = await StartExt(ExtCsproj("9.12.0", auralize: pin));
        var table = rig.Snapshot.Repos[ExtEntry.Repo].ReleaseTable!;
        Assert.Equal(TableState.Ready, table.State);
        var audio = AskExt(rig.Tools, """{"component":"ExtAudio","repo":"test/Ext"}""");
        Assert.DoesNotContain("STALE", audio.Text, StringComparison.Ordinal);
        // The members come from the version pinned, not from the highest one.
        Assert.Contains($"package {pin} (", audio.Text, StringComparison.Ordinal);
        var missing = AskExt(rig.Tools, """{"component":"ExtAudio","repo":"test/Ext","member":"Nope"}""");
        Assert.Contains("Nope is not a parameter, event or method of ExtAudio", missing.Text, StringComparison.Ordinal);
    }

    // ---------------- ExternalBases.Parse: several versions of one package ----------------

    private const string Sha88 = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==";

    internal static string Pkg(string id, string version, string commit = "0000000000000000000000000000000000000000", string types = "") =>
        $$"""{"id":"{{id}}","version":"{{version}}","sha512":"{{Sha88}}","repository":"https://github.com/a/b","commit":"{{commit}}","license":"MIT","types":[{{types}}]}""";

    internal static string File_(params string[] packages) => $$"""{"schema":1,"packages":[{{string.Join(",", packages)}}]}""";

    [Fact]
    public void Two_versions_of_one_package_id_are_accepted_and_the_same_id_and_version_twice_is_refused()
    {
        var two = ExternalBases.Parse(File_(Pkg("A", "1.0.0", "1111111111111111111111111111111111111111"), Pkg("A", "1.1.0", "2222222222222222222222222222222222222222")));
        Assert.Equal(["1.0.0", "1.1.0"], two.Select(p => p.Version).Order(StringComparer.Ordinal));
        var e = Assert.Throws<InvalidDataException>(() => ExternalBases.Parse(File_(Pkg("A", "1.0.0"), Pkg("a", "1.0.0"))));
        Assert.Equal("external-bases.json: a package is recorded twice", e.Message);
    }
}
