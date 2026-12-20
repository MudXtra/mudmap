using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// Answer paths outside a single component answer decide through <see cref="Certainty"/> (cross-review F3, F5;
/// security review S3): the name rule before a unique hit is taken, the list across repositories, and the extra lines of
/// a not-found.
/// </summary>
public sealed class AnswerPathTests
{
    private const string NotConfirmed = "not a confirmed not-found";
    private const string OtherSha = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";

    private static ComponentAnswer Run(ComponentsSnapshot snap, string tool, string json) =>
        new ComponentTools(new FakeSnapshots { Value = snap }, Options.Create(new ComponentOptions { Enabled = true }))
            .Run(tool, JsonNode.Parse(json)!.AsObject());

    private static ComponentAnswer Api(ComponentsSnapshot snap, string json) => Run(snap, ComponentTools.ApiTool, json);

    private static ComponentAnswer List(ComponentsSnapshot snap, string json) => Run(snap, ComponentTools.ListTool, json);

    private static ComponentTable WithState(ComponentTable t, TableState state)
    {
        var copy = new ComponentTable
        {
            Repo = t.Repo, Source = t.Source, Version = t.Version, Commit = t.Commit, State = state, License = t.License,
            DetectedLicense = t.DetectedLicense, Types = t.Types, Components = t.Components, Failures = t.Failures, Pins = t.Pins,
            TargetFramework = t.TargetFramework, Problems = t.Problems, Unresolved = t.Unresolved, BuiltAt = t.BuiltAt,
        };
        copy.SetDependencies(t.Dependencies);
        return copy;
    }

    // An extension whose table has a public MudDatePicker with a base no table has, beside its component.
    private static RepoTables ExtWithOrphan()
    {
        var dir = TestRepo.Create(
            ("src/MudX/MudX.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="MudBlazor" Version="9.14.0" /></ItemGroup>""")),
            ("src/MudX/A.cs", "namespace MudX; public class MudXPicker : MudBlazor.MudPicker<string> { } public class MudDatePicker : Elsewhere.Thing { }"),
            ("LICENSE", TestRepo.MitText));
        var t = TestRepo.Build(dir, ["src/MudX"], repo: "MudXtra/MudX", version: "9.14.1", commit: Synthetic.ExtSha, deps: [("MudBlazor", Synthetic.Release)]);
        return Synthetic.ExtRepo() with { ReleaseTable = t };
    }

    private static void NotCategorical(ComponentAnswer a)
    {
        Assert.True(a.IsError, a.Text);
        Assert.StartsWith("UNAVAILABLE:", a.Text, StringComparison.Ordinal);
        Assert.Contains(NotConfirmed, a.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(" is not a parameter, event or method of ", a.Text, StringComparison.Ordinal);
    }

    // ---------------- F3: the name rule ----------------

    [Fact]
    public void F3_a_hit_is_labelled_and_its_member_not_found_uncertain_when_another_public_class_of_the_name_has_an_unresolved_base()
    {
        var snap = Synthetic.Snapshot(Synthetic.CoreRepo(), ExtWithOrphan());
        var positive = Api(snap, """{"component":"MudDatePicker"}""");
        Assert.False(positive.IsError, positive.Text);
        Assert.StartsWith("UNAVAILABLE: MudXtra/MudX also has a public class MudDatePicker (namespace MudX) whose base class Thing is not in the tables",
            positive.Text, StringComparison.Ordinal);
        NotCategorical(Api(snap, """{"component":"MudDatePicker","member":"Nope"}"""));
    }

    [Fact]
    public void F3_two_components_of_one_name_in_one_table_make_the_name_uncertain()
    {
        var dir = TestRepo.Create(("src/MudBlazor/MudBlazor.csproj", TestRepo.Csproj()), ("src/MudBlazor/Core.cs", Synthetic.Core),
            ("src/MudBlazor/Twins.cs", "namespace MudBlazor.Alpha { public class Twin : MudBlazor.MudComponentBase { } }\nnamespace MudBlazor.Beta { public class Twin : MudBlazor.MudComponentBase { } }\n"),
            ("LICENSE", TestRepo.MitText));
        var core = TestRepo.Build(dir, ["src/MudBlazor"], repo: ComponentManifest.CoreRepo, version: "9.14.0", commit: Synthetic.ReleaseSha);
        var snap = Synthetic.Snapshot(Synthetic.CoreRepo(release: core));
        Assert.StartsWith("UNAVAILABLE: MudBlazor/MudBlazor also has a component Twin", Api(snap, """{"component":"Twin"}""").Text, StringComparison.Ordinal);
        NotCategorical(Api(snap, """{"component":"Twin","member":"Nope"}"""));
    }

    [Fact]
    public void F3_recovery_without_another_class_of_the_name_the_answer_is_unlabelled_and_the_member_not_found_categorical()
    {
        // Asked of the repository that has only the component, nothing shares its name.
        var snap = Synthetic.Snapshot(Synthetic.CoreRepo(), ExtWithOrphan());
        Assert.StartsWith("MudBlazor/MudBlazor · release", Api(snap, """{"component":"MudDatePicker","repo":"MudBlazor/MudBlazor"}""").Text, StringComparison.Ordinal);
        var member = Api(snap, """{"component":"MudDatePicker","repo":"MudBlazor/MudBlazor","member":"Nope"}""");
        Assert.True(member.IsError);
        Assert.Contains("Nope is not a parameter, event or method of MudDatePicker", member.Text, StringComparison.Ordinal);
    }

    // ---------------- F5: the list across repositories and the extra lines ----------------

    [Fact]
    public void F5_the_list_across_repositories_labels_a_partial_table_and_names_a_library_with_no_table()
    {
        var snap = Synthetic.Snapshot(
            Synthetic.CoreRepo(release: WithState(Synthetic.Release, TableState.Partial)),
            Synthetic.ExtRepo() with { ReleaseTable = null, ReleaseProblem = "build failed" });
        var a = List(snap, """{"query":"Picker"}""");
        var lines = a.Text.Split('\n');
        Assert.StartsWith("PARTIAL: the table of MudBlazor/MudBlazor is partial", lines[0], StringComparison.Ordinal);
        Assert.Contains("UNAVAILABLE: MudXtra/MudX has no table now, so its components are not in this list.", lines);
        Assert.Contains("  MudDatePicker · MudBlazor/MudBlazor · PARTIAL", lines);
    }

    [Fact]
    public void F5_recovery_the_list_across_repositories_over_ready_tables_has_no_label()
    {
        var a = List(Synthetic.Ready(), """{"query":"Picker"}""");
        Assert.StartsWith("Mud Maps component tables", a.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("PARTIAL", a.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("UNAVAILABLE", a.Text, StringComparison.Ordinal);
    }

    // ---------------- S3: an app or a repository with no component library ----------------

    [Theory]
    [InlineData("MudBlazor/TryMudBlazor", "MudBlazor/TryMudBlazor ships no components (it is an app).")]
    [InlineData("MudBlazor/MudBlazor.Icons", "MudBlazor/MudBlazor.Icons ships no components (it has no component library).")]
    public void S3_component_api_for_an_app_or_a_repository_with_no_library_says_only_that(string repo, string text)
    {
        var e = ComponentManifest.Default.Single(x => x.Repo == repo);
        var r = new RepoTables(e, null, null, null, null, 0);
        var a = Api(Synthetic.Snapshot(Synthetic.CoreRepo(), r), $$"""{"component":"MudButton","repo":"{{repo}}"}""");
        Assert.True(a.IsError);
        Assert.Equal(text, a.Text);
        Assert.DoesNotContain(NotConfirmed, a.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void S3_component_api_for_a_library_with_no_table_appends_that_it_is_not_a_confirmed_not_found()
    {
        // The other half of S3 (security review I7): a library whose tables are null was not searched.
        var snap = Synthetic.Snapshot(Synthetic.CoreRepo(), Synthetic.ExtRepo() with { ReleaseTable = null });
        var a = Api(snap, """{"component":"MudButton","repo":"MudXtra/MudX"}""");
        Assert.True(a.IsError);
        Assert.EndsWith(" Whether MudButton is a component there is not known: this is not a confirmed not-found.", a.Text, StringComparison.Ordinal);
    }

    // ---------------- cross-review A1: a name-only hit while another library is missing or doubtful ----------------

    public static TheoryData<string, string> A1Others() => new()
    {
        { "no table", "there is no table for MudXtra/MudX" },
        { "partial", "the table of MudXtra/MudX is partial" },
    };

    private static RepoTables A1Ext(string kind) => kind == "no table"
        ? Synthetic.ExtRepo() with { ReleaseTable = null }
        : Synthetic.ExtRepo() with { ReleaseTable = WithState(Synthetic.Ext, TableState.Partial) };

    [Theory]
    [MemberData(nameof(A1Others))]
    public void A1_a_name_only_hit_is_labelled_and_its_member_not_found_uncertain_when_another_library_is_missing_or_doubtful(string kind, string reason)
    {
        var snap = Synthetic.Snapshot(Synthetic.CoreRepo(), A1Ext(kind));
        var hit = Api(snap, """{"component":"MudDatePicker"}""");
        Assert.False(hit.IsError, hit.Text);
        Assert.StartsWith($"UNAVAILABLE: MudDatePicker was found only in MudBlazor/MudBlazor, but not every other library could be searched with certainty ({reason}), so a component of this name in one of them may be the one meant.", hit.Text, StringComparison.Ordinal);
        Assert.Contains("MudDatePicker · namespace MudBlazor", hit.Text, StringComparison.Ordinal);

        var member = Api(snap, """{"component":"MudDatePicker","member":"NoSuchMember"}""");
        NotCategorical(member);
        Assert.Contains(reason, member.Text, StringComparison.Ordinal);

        // A member that exists still answers, with the label.
        var found = Api(snap, """{"component":"MudDatePicker","member":"Label"}""");
        Assert.False(found.IsError, found.Text);
        Assert.StartsWith("UNAVAILABLE: MudDatePicker was found only in", found.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A1_control_with_every_library_certain_the_hit_has_no_label_and_the_member_not_found_is_categorical()
    {
        var snap = Synthetic.Ready();
        var hit = Api(snap, """{"component":"MudDatePicker"}""");
        Assert.DoesNotContain("was found only in", hit.Text, StringComparison.Ordinal);
        var member = Api(snap, """{"component":"MudDatePicker","member":"NoSuchMember"}""");
        Assert.True(member.IsError);
        Assert.Contains("NoSuchMember is not a parameter, event or method of MudDatePicker", member.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(NotConfirmed, member.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A1_a_question_with_repo_is_not_labelled_for_other_libraries()
    {
        var snap = Synthetic.Snapshot(Synthetic.CoreRepo(), A1Ext("no table"));
        var hit = Api(snap, """{"component":"MudDatePicker","repo":"MudBlazor/MudBlazor"}""");
        Assert.DoesNotContain("was found only in", hit.Text, StringComparison.Ordinal);
    }

    // ---------------- owner decision 2026-11-27: ThemeManager and MudXThemeCreator are not in the component lookups ----------------

    [Theory]
    [InlineData("MudBlazor/ThemeManager")]
    [InlineData("MudXtra/MudXThemeCreator")]
    public void A_repository_left_out_of_the_component_lookups_answers_as_one_with_no_component_tables(string repo)
    {
        var snap = Synthetic.Ready();
        Assert.DoesNotContain(repo, snap.Repos.Keys);
        var api = Api(snap, $$"""{"component":"MudThemeManager","repo":"{{repo}}"}""");
        Assert.True(api.IsError);
        Assert.Equal($"{repo} has no component tables on this server.", api.Text);
        // A question by name alone does not claim the name is in no mapped repository: its scope is the repositories with tables.
        var byName = Api(snap, """{"component":"MudThemeManager"}""");
        Assert.StartsWith("MudThemeManager is not a component in any repository with component tables (latest NuGet releases).", byName.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(repo, List(snap, "{}").Text, StringComparison.Ordinal);
    }
}
