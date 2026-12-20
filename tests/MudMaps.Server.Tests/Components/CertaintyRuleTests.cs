using System.Text.Json.Nodes;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The rule of <see cref="Certainty"/>, tested across its sources of uncertainty (cross-review): for each one, driven
/// through the daily table runs, a negative answer is not categorical (component and member alike), a
/// positive answer is labelled, health counts it, and recovery at the same commit clears all of it. Every assertion is on
/// an answer or on health, never on the service's own bookkeeping. The literal is written out rather than taken from
/// <see cref="Certainty.NotConfirmed"/>, so these tests also run against code that predates it.
/// </summary>
public sealed partial class ComponentRecoveryTests
{
    private const string NotConfirmed = "not a confirmed not-found";
    private const string CoreNext = "8888888888888888888888888888888888888888";
    private const string RelNext = "9999999999999999999999999999999999999999";

    private const string CoreSplitBase = """
        namespace Core;
        public abstract partial class CoreBase : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public string? Class { get; set; } }
        public class CoreButton : CoreBase { [Parameter] public int Size { get; set; } }
        """;

    private const string CoreSplitTone = """
        namespace Core;
        public abstract partial class CoreBase { [Parameter] public string? Tone { get; set; } }
        public class CoreExtra : CoreBase { }
        """;

    // The same declarations, in a file nested past the 256 limit: the file fails to read, so Tone and CoreExtra are missing.
    private static readonly string CoreSplitToneTooDeep = CoreSplitTone.Replace("public class CoreExtra : CoreBase { }",
        "public class CoreExtra : CoreBase { void F() { " + new string('{', 300) + new string('}', 300) + " } }", StringComparison.Ordinal);

    private const string RelExtraSource = "namespace Rel;\npublic class RelExtra : Core.CoreExtra { }\n";

    private static readonly (string, string)[] CoreNextFiles = [("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreSource), ("LICENSE", TestRepo.MitText)];

    /// <summary>Every source of uncertainty the rule names that a release table can have (there are no branch tables).</summary>
    public enum Source
    {
        MissingPin,
        PartialDependency,
        FailedRebuildSameCommit,
        StaleRelease,
        ReleaseCheckFailing,
        UnparsableSource,
    }

    /// <summary>What is asked in a scenario: a component that exists, and the repository it is asked of.</summary>
    private sealed record Question(string Component, string Repo)
    {
        public string Positive => Json(Component, null);
        public string Member => Json(Component, "Nope");
        public string Absent => Json("RelNope", null);

        private string Json(string component, string? member)
        {
            var o = new JsonObject { ["component"] = component, ["repo"] = Repo };
            if (member is not null) o["member"] = member;
            return o.ToJsonString();
        }
    }

    private static ComponentAnswer Ask(ComponentTools tools, string json) => tools.Run(ComponentTools.ApiTool, JsonNode.Parse(json)!.AsObject());

    private static void AssertNotCategorical(ComponentAnswer a)
    {
        Assert.True(a.IsError, a.Text);
        Assert.Contains(NotConfirmed, a.Text, StringComparison.Ordinal);
        Assert.StartsWith("UNAVAILABLE:", a.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(" is not a component in ", a.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(" is not a parameter, event or method of ", a.Text, StringComparison.Ordinal);
    }

    private static void AssertCategorical(ComponentAnswer a)
    {
        Assert.True(a.IsError, a.Text);
        Assert.DoesNotContain(NotConfirmed, a.Text, StringComparison.Ordinal);
        Assert.True(a.Text.Contains(" is not a component in ", StringComparison.Ordinal)
                    || a.Text.Contains(" is not a parameter, event or method of ", StringComparison.Ordinal), a.Text);
    }

    private static bool Labelled(ComponentAnswer a) =>
        a.Text.StartsWith("STALE:", StringComparison.Ordinal) || a.Text.StartsWith("UNAVAILABLE:", StringComparison.Ordinal)
        || a.Text.StartsWith("PARTIAL:", StringComparison.Ordinal);

    private static (string State, int Stale, int Unknown) Health(IComponentSnapshotSource tables) =>
        ComponentHealth.Read(tables, new ComponentOptions { Enabled = true });

    [Theory]
    [InlineData(Source.MissingPin)]
    [InlineData(Source.PartialDependency)]
    [InlineData(Source.FailedRebuildSameCommit)]
    [InlineData(Source.StaleRelease)]
    [InlineData(Source.ReleaseCheckFailing)]
    [InlineData(Source.UnparsableSource)]
    public async Task Each_source_of_uncertainty_makes_negatives_not_categorical_labels_positives_counts_in_health_and_clears_on_recovery(Source source)
    {
        await using var rig = await Start();
        var tools = rig.Tools;
        var release = new Question("RelButton", RelEntry.Repo);
        Question[] asked;

        // ---- The failure ----
        switch (source)
        {
            case Source.MissingPin:
                // A new release pins a version NuGet does not list: 1.1.* of a library whose only version is 1.0.0.
                await rig.RunAsync();
                rig.Map.With("Test.Rel", RelEntry.Repo, ("2.0.0", RelRelease, true), ("2.1.0", RelNext, true));
                rig.Codeload.Add(RelEntry.Repo, RelNext, ("src/Rel/Rel.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="MudBlazor" Version="1.1.*" /></ItemGroup>""")),
                    ("src/Rel/Rel.cs", RelSource), ("LICENSE", TestRepo.MitText));
                await rig.RunAsync();
                asked = [release with { Component = "RelPlain" }];
                break;
            case Source.PartialDependency:
                // The pinned release table is Partial from the start: a file of it is nested too deeply.
                rig.Codeload.Add(CoreEntry.Repo, CoreRelease, ("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreSplitBase),
                    ("src/Core/Tone.cs", CoreSplitToneTooDeep), ("LICENSE", TestRepo.MitText));
                rig.Codeload.Add(RelEntry.Repo, RelRelease, ("src/Rel/Rel.csproj", RelCsproj), ("src/Rel/Rel.cs", RelSource), ("src/Rel/Extra.cs", RelExtraSource),
                    ("LICENSE", TestRepo.MitText));
                await rig.RunAsync();
                asked = [release];
                // The member is inherited from the file that was not read: Tone.
                AssertNotCategorical(Ask(tools, release.Positive.Replace("}", ",\"member\":\"Tone\"}", StringComparison.Ordinal)));
                // A class whose base is in that file is not called absent either.
                AssertNotCategorical(Ask(tools, release.Positive.Replace("RelButton", "RelExtra", StringComparison.Ordinal)));
                break;
            case Source.FailedRebuildSameCommit:
                // The same release, new inputs: a newer pinned release appears, and the rebuild for it fails.
                await rig.RunAsync();
                rig.Map.With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true), ("1.0.1", CoreNext, true));
                rig.Codeload.Add(CoreEntry.Repo, CoreNext, CoreNextFiles);
                rig.Codeload.Remove(RelEntry.Repo, RelRelease);
                await rig.RunAsync();
                asked = [release];
                break;
            case Source.StaleRelease:
                // A newer release whose archive cannot be had: the older release table answers.
                await rig.RunAsync();
                rig.Map.With("Test.Rel", RelEntry.Repo, ("2.0.0", RelRelease, true), ("2.1.0", RelNext, true));
                await rig.RunAsync();
                asked = [release];
                // The component only the newer release has is not called absent.
                AssertNotCategorical(Ask(tools, release.Positive.Replace("RelButton", "RelNew", StringComparison.Ordinal)));
                break;
            case Source.ReleaseCheckFailing:
                await rig.RunAsync();
                rig.NuGet.Down.Add("MudBlazor");
                await rig.RunAsync();
                await rig.RunAsync();
                asked = [new Question("CoreButton", CoreEntry.Repo)];
                break;
            case Source.UnparsableSource:
                // A new release with source Roslyn reads only with errors: it is not read in part (cross-review F4).
                await rig.RunAsync();
                rig.Map.With("Test.Rel", RelEntry.Repo, ("2.0.0", RelRelease, true), ("2.1.0", RelNext, true));
                rig.Codeload.Add(RelEntry.Repo, RelNext, ("src/Rel/Rel.csproj", RelCsproj), ("src/Rel/Rel.cs", RelSource),
                    ("src/Rel/Broken.cs", "namespace Rel;\npublic class RelBroken : Core.CoreButton { int A; ) int B; }\n"), ("LICENSE", TestRepo.MitText));
                await rig.RunAsync();
                asked = [release];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(source));
        }

        foreach (var q in asked)
        {
            var positive = Ask(tools, q.Positive);
            Assert.False(positive.IsError, positive.Text);
            Assert.True(Labelled(positive), positive.Text);
            AssertNotCategorical(Ask(tools, q.Member));
            AssertNotCategorical(Ask(tools, q.Absent));
        }
        var sick = Health(rig);
        Assert.True(sick.State != "ready" || sick.Stale > 0, $"health {sick}");
        if (source == Source.ReleaseCheckFailing) Assert.Equal(1, sick.Unknown);

        // ---- The recovery, with no new release of the library asked about ----
        switch (source)
        {
            case Source.MissingPin:
                // A release that satisfies the pin appears; the Rel commit is unchanged.
                rig.Map.With("MudBlazor", CoreEntry.Repo, ("1.0.0", CoreRelease, true), ("1.1.0", CoreNext, true));
                rig.Codeload.Add(CoreEntry.Repo, CoreNext, CoreNextFiles);
                break;
            case Source.PartialDependency:
                rig.Codeload.Add(CoreEntry.Repo, CoreRelease, ("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreSplitBase),
                    ("src/Core/Tone.cs", CoreSplitTone), ("LICENSE", TestRepo.MitText));
                break;
            case Source.FailedRebuildSameCommit:
                rig.Codeload.Add(RelEntry.Repo, RelRelease, RelFiles);
                break;
            case Source.StaleRelease:
                rig.Codeload.Add(RelEntry.Repo, RelNext, ("src/Rel/Rel.csproj", RelCsproj),
                    ("src/Rel/Rel.cs", RelSource + "public class RelNew : Microsoft.AspNetCore.Components.ComponentBase { }\n"), ("LICENSE", TestRepo.MitText));
                break;
            case Source.ReleaseCheckFailing:
                rig.NuGet.Down.Clear();
                break;
            case Source.UnparsableSource:
                // The same commit served again whole (as a fixed fetch would): the table is built again the next run.
                rig.Codeload.Add(RelEntry.Repo, RelNext, ("src/Rel/Rel.csproj", RelCsproj), ("src/Rel/Rel.cs", RelSource),
                    ("src/Rel/Broken.cs", "namespace Rel;\npublic class RelBroken : Core.CoreButton { int A; int B; }\n"), ("LICENSE", TestRepo.MitText));
                break;
        }
        await rig.RunAsync();

        foreach (var q in asked)
        {
            var positive = Ask(tools, q.Positive);
            Assert.False(positive.IsError, positive.Text);
            Assert.False(Labelled(positive), positive.Text);
            AssertCategorical(Ask(tools, q.Member));
            AssertCategorical(Ask(tools, q.Absent));
        }
        if (source == Source.PartialDependency)
        {
            Assert.False(Ask(tools, release.Positive.Replace("}", ",\"member\":\"Tone\"}", StringComparison.Ordinal)).IsError);
            Assert.False(Ask(tools, release.Positive.Replace("RelButton", "RelExtra", StringComparison.Ordinal)).IsError);
        }
        if (source == Source.MissingPin)
        {
            // The pin resolves now: the table at the unchanged commit inherits from the pinned table.
            var b = rig.Snapshot.Repos[RelEntry.Repo].ReleaseTable!;
            Assert.Equal((RelNext, "1.1.0"), (b.Commit, b.Pins["MudBlazor"]));
        }
        if (source == Source.StaleRelease) Assert.False(Ask(tools, release.Positive.Replace("RelButton", "RelNew", StringComparison.Ordinal)).IsError);
        Assert.Equal(("ready", 0, 0), Health(rig));
    }

    // ---------------- M1: a project file that cannot be parsed ----------------

    [Fact]
    public async Task M1_a_project_file_that_cannot_be_parsed_makes_the_table_partial_and_is_read_again_at_the_same_commit()
    {
        await using var rig = await Start();
        rig.Codeload.Add(RelEntry.Repo, RelRelease, ("src/Rel/Rel.csproj", "<Project><PropertyGroup>"), ("src/Rel/Rel.cs", RelSource), ("LICENSE", TestRepo.MitText));
        await rig.RunAsync();

        // Its pins are unknown, so the table is not Ready and a not-found is not confirmed.
        var broken = rig.Snapshot.Repos[RelEntry.Repo].ReleaseTable!;
        Assert.Equal(TableState.Partial, broken.State);
        Assert.Contains(broken.Failures, f => f.File == "src/Rel/Rel.csproj");
        AssertNotCategorical(Ask(rig.Tools, """{"component":"RelButton","repo":"test/Rel"}"""));

        // Served whole at the same commit: read again, with its pin.
        rig.Codeload.Add(RelEntry.Repo, RelRelease, RelFiles);
        await rig.RunAsync();
        var good = rig.Snapshot.Repos[RelEntry.Repo].ReleaseTable!;
        Assert.Equal((RelRelease, TableState.Ready, "1.0.0"), (good.Commit, good.State, good.Pins["MudBlazor"]));
        Assert.Contains("RelButton", good.Components.Keys);
    }

    // ---------------- A class whose base is in no mapped repository ----------------

    [Fact]
    public async Task A_class_whose_base_no_mapped_repository_has_is_never_called_absent_and_does_not_count_against_the_table()
    {
        await using var rig = await Start();
        rig.Codeload.Add(RelEntry.Repo, RelRelease, ("src/Rel/Rel.csproj", RelCsproj), ("src/Rel/Rel.cs", RelSource),
            ("src/Rel/Orphan.cs", "namespace Rel;\npublic class RelOrphan : Elsewhere.MarkdownBase { }\n"), ("LICENSE", TestRepo.MitText));
        await rig.RunAsync();

        var a = Ask(rig.Tools, """{"component":"RelOrphan","repo":"test/Rel"}""");
        AssertNotCategorical(a);
        Assert.StartsWith("UNAVAILABLE: RelOrphan is a public class in test/Rel whose base class MarkdownBase is not in the tables", a.Text, StringComparison.Ordinal);
        // The rest of the table is complete: other names stay categorical, and health is ready (the rule's stated exception).
        AssertCategorical(Ask(rig.Tools, """{"component":"RelNope","repo":"test/Rel"}"""));
        Assert.Equal(("ready", 0, 0), Health(rig));
    }
}
