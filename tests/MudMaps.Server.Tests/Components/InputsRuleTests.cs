using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The inputs rule (cross-review F4), by kind: Ready means every input was read. Whatever could hold an input and
/// was not read reaches the failure collector, so the table is Partial, while another component of the same version is
/// still there; and markup Razor allows in a code block is not mistaken for unreadable C#.
/// </summary>
public sealed class InputsRuleTests
{
    private const string Good = "namespace Lib; public class GoodOne : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Kept { get; set; } }";

    private static string Repo(params (string Path, string Text)[] files) =>
        TestRepo.Create([("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Good.cs", Good), ("LICENSE", TestRepo.MitText), .. files]);

    private static ComponentTable Build(string dir) => TestRepo.Build(dir, ["src/Lib"]);

    private static void PartialWith(ComponentTable t, string file, string reason)
    {
        Assert.Equal(TableState.Partial, t.State);
        Assert.Contains(t.Failures, f => f.File == file && f.Reason == reason);
        Assert.Contains("GoodOne", t.Components.Keys);
    }

    [Fact]
    public void A_directory_that_cannot_be_listed_is_reported_and_read_again_when_it_can()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Repo(("src/Lib/Deep/Hidden.cs", "namespace Lib; public class Hidden : Microsoft.AspNetCore.Components.ComponentBase { }"));
        var deep = Path.Combine(dir, "src/Lib/Deep");
        File.SetUnixFileMode(deep, UnixFileMode.None);
        try
        {
            PartialWith(Build(dir), "src/Lib/Deep", "directory could not be listed");
        }
        finally
        {
            File.SetUnixFileMode(deep, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var again = Build(dir);
        Assert.Equal(TableState.Ready, again.State);
        Assert.Contains("Hidden", again.Components.Keys);
    }

    [Fact]
    public void A_link_is_not_followed_and_is_reported()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = TestRepo.Create(("Linked.cs", "namespace Lib; public class Linked : Microsoft.AspNetCore.Components.ComponentBase { }"));
        var dir = Repo();
        File.CreateSymbolicLink(Path.Combine(dir, "src/Lib/Linked.cs"), Path.Combine(outside, "Linked.cs"));
        Directory.CreateSymbolicLink(Path.Combine(dir, "src/Lib/LinkedDir"), outside);
        var t = Build(dir);
        PartialWith(t, "src/Lib/Linked.cs", "is a link, not read");
        Assert.Contains(t.Failures, f => f.File == "src/Lib/LinkedDir" && f.Reason == "is a link, not read");
        Assert.DoesNotContain("Linked", t.Components.Keys);
    }

    [Fact]
    public void A_folder_deeper_than_the_limit_is_reported()
    {
        var path = "src/Lib/" + string.Join('/', Enumerable.Range(0, WorkingTreeLimit + 1).Select(i => "d" + i)) + "/Deep.cs";
        var dir = Repo((path, "namespace Lib; public class TooDeep : Microsoft.AspNetCore.Components.ComponentBase { }"));
        var t = Build(dir);
        Assert.Equal(TableState.Partial, t.State);
        Assert.Contains(t.Failures, f => f.Reason == "nested too deep in folders");
        Assert.Contains("GoodOne", t.Components.Keys);
    }

    private const int WorkingTreeLimit = 32;

    [Fact]
    public void A_missing_library_path_is_reported()
    {
        var dir = Repo();
        var t = TestRepo.Build(dir, ["src/Lib", "src/Gone"]);
        Assert.Contains(t.Failures, f => f.File == "src/Gone" && f.Reason == "library path is missing");
        Assert.Equal(TableState.Partial, t.State);
    }

    [Fact]
    public void Source_that_parses_only_with_errors_is_not_read_in_part()
    {
        // Roslyn recovers from the stray token and still finds the class: a read that ignores errors would keep it.
        var dir = Repo(("src/Lib/Broken.cs", "namespace Lib; public class Broken : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int A { get; set; } ) [Parameter] public int B { get; set; } }"));
        PartialWith(Build(dir), "src/Lib/Broken.cs", "could not be parsed");
    }

    [Fact]
    public void A_razor_code_block_whose_markup_does_not_close_is_not_read()
    {
        var dir = Repo(("src/Lib/Open.razor", "@code {\n    private RenderFragment F => @<div><span></div>;\n    [Parameter] public int P { get; set; }\n}\n"));
        PartialWith(Build(dir), "src/Lib/Open.razor", "a code block never closes or nests too deeply");
    }

    [Fact]
    public void A_razor_code_block_with_a_syntax_error_is_not_read_and_its_class_stays()
    {
        var dir = Repo(("src/Lib/Bad.razor", "@code {\n    [Parameter] public int P { get; set; } )\n    [Parameter] public int Q { get; set; }\n}\n"));
        var t = Build(dir);
        PartialWith(t, "src/Lib/Bad.razor", "could not be parsed");
        Assert.Contains("Bad", t.Components.Keys);
    }

    [Fact]
    public void Markup_razor_allows_in_a_code_block_is_not_mistaken_for_unreadable_csharp()
    {
        var dir = Repo(("src/Lib/Marked.razor", """
            @code {
                private RenderFragment Chip => @<span class="@Css" title='it"s'>@Label.ToUpper()</span>;
                private void RenderLabel(RenderTreeBuilder __builder)
                {
                    <span class="label">
                        @if (Items.Count(i => i.Length < 3) > 0)
                        {
                            foreach (var x in Items.Cast<object>()) { <b>@x</b> }
                        }
                        else
                        {
                            <i>none</i>
                        }
                    </span>
                    @Label
                    @: plain text
                }
                private RenderFragment Wrapped => Wrap(@<p>@(new Dictionary<string, object?>
                    {
                        ["a"] = 1
                    }.Count)</p>);
                [Parameter] public string Label { get; set; } = "";
                [Parameter] public List<string> Items { get; set; } = new();
            }
            """));
        var t = Build(dir);
        Assert.Empty(t.Failures);
        Assert.Equal(TableState.Ready, t.State);
        Assert.Equal(["Label", "Items"], t.Components["Marked"].Parameters.Select(p => p.Property.Name));
    }

    [Theory]
    [InlineData("""<ItemGroup Condition="'$(Configuration)' == 'Debug'"><PackageReference Include="MudBlazor" Version="1.0.0" /></ItemGroup>""", "a condition on a pinned package could not be evaluated")]
    [InlineData("""<PropertyGroup Condition="'$(Configuration)' == 'Debug'"><RootNamespace>Other</RootNamespace></PropertyGroup>""", "a condition on a property could not be evaluated")]
    [InlineData("""<ItemGroup><Using Include="Lib" Condition="'$(X)' == 'y'" /></ItemGroup>""", "a condition on a Using item could not be evaluated")]
    [InlineData("""<Import Project="..\..\elsewhere.props" />""", "imports a project file that is not read")]
    [InlineData("""<Import Project="$(MSBuildThisFileDirectory)x.props" />""", "imports a project file that is not read")]
    public void A_project_file_this_reader_cannot_work_out_is_reported(string extra, string reason)
    {
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj(extra: extra)), ("src/Lib/Good.cs", Good), ("LICENSE", TestRepo.MitText));
        PartialWith(Build(dir), "src/Lib/Lib.csproj", reason);
    }

    [Theory]
    [InlineData("""<ItemGroup Condition=" '$(TargetFramework)' == 'net10.0' "><PackageReference Include="MudBlazor" Version="1.0.0" /></ItemGroup>""")]
    [InlineData("""<PropertyGroup Condition="'$(Configuration)' == 'Debug'"><VersionSuffix>dev</VersionSuffix></PropertyGroup>""")]
    [InlineData("""<PropertyGroup><Fw Condition="'$(Fw)' == ''">net10.0</Fw><TargetFrameworks>$(Fw)</TargetFrameworks></PropertyGroup>""")]
    public void A_project_file_condition_this_reader_can_work_out_is_not_a_failure(string extra)
    {
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj(extra: extra)), ("src/Lib/Good.cs", Good), ("LICENSE", TestRepo.MitText));
        var t = Build(dir);
        Assert.Empty(t.Failures);
        Assert.Equal(TableState.Ready, t.State);
    }

    // ---------------- cross-review A2: what the project-facts reader could miss ----------------

    private static readonly HashSet<string> Mapped = new(StringComparer.OrdinalIgnoreCase) { "MudBlazor" };

    private static (ProjectFacts Facts, List<FileFailure> Failures) Facts(string csprojExtra, string? props = null)
    {
        var files = new List<SourceFile> { new("src/Lib/Lib.csproj", TestRepo.Csproj(extra: csprojExtra)) };
        if (props is not null) files.Add(new("Directory.Build.props", $"<Project>{props}</Project>"));
        var failures = new List<FileFailure>();
        return (ProjectFacts.Read(files, ["src/Lib"], Mapped, failures), failures);
    }

    [Fact]
    public void A2_a_mapped_reference_in_an_auto_imported_props_file_is_a_pin()
    {
        var (facts, failures) = Facts("", """<ItemGroup><PackageReference Include="MudBlazor" Version="9.14.0" /></ItemGroup>""");
        Assert.Empty(failures);
        Assert.Equal("9.14.0", facts.Pins["MudBlazor"]);
    }

    [Theory]
    [InlineData("""<Choose><When Condition="'$(X)' == 'y'"><ItemGroup><PackageReference Include="MudBlazor" Version="9.14.0" /></ItemGroup></When></Choose>""")]
    [InlineData("""<Choose><When Condition="'$(X)' == 'y'"><PropertyGroup><RootNamespace>Other</RootNamespace></PropertyGroup></When></Choose>""")]
    [InlineData("""<Choose><Otherwise><ItemGroup><Using Include="Lib" /></ItemGroup></Otherwise></Choose>""")]
    public void A2_a_Choose_group_that_sets_what_the_reader_reads_is_reported(string extra)
    {
        var (_, failures) = Facts(extra);
        Assert.Contains(failures, f => f.File == "src/Lib/Lib.csproj" && f.Reason == "a Choose group could not be evaluated");
    }

    [Fact]
    public void A2_control_a_Choose_group_that_sets_nothing_the_reader_reads_is_not_a_failure()
    {
        var (_, failures) = Facts("""<Choose><When Condition="'$(X)' == 'y'"><PropertyGroup><VersionSuffix>dev</VersionSuffix></PropertyGroup></When></Choose>""");
        Assert.Empty(failures);
    }

    [Fact]
    public void A2_a_version_that_depends_on_a_conditional_property_through_a_second_property_is_reported()
    {
        var (_, failures) = Facts("""<ItemGroup><PackageReference Include="MudBlazor" Version="$(MudVersion)" /></ItemGroup>""",
            """<PropertyGroup><MudVersion>$(MudBase)</MudVersion></PropertyGroup><PropertyGroup Condition="'$(Configuration)' == 'Debug'"><MudBase>9.13.0</MudBase></PropertyGroup>""");
        Assert.Contains(failures, f => f.File == "Directory.Build.props" && f.Reason == "a condition on a property could not be evaluated");
    }

    // ---------------- cross-review K-4: a property chain that does not settle reaches the failure collector ----------------

    // Written deepest first: a round that reads the file top to bottom then adds one level, not the whole chain.
    private static string Chain(int length, string last, bool conditionalLast) =>
        "<PropertyGroup>" + string.Concat(Enumerable.Range(0, length).Reverse().Select(i => $"<P{i}>$(P{i + 1})</P{i}>")) + "</PropertyGroup>"
        + (conditionalLast ? $"<PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\"><P{length}>{last}</P{length}></PropertyGroup>" : $"<PropertyGroup><P{length}>{last}</P{length}></PropertyGroup>");

    private const string PinOnP0 = """<ItemGroup><PackageReference Include="MudBlazor" Version="$(P0)" /></ItemGroup>""";

    [Fact]
    public void K4_a_used_property_chain_longer_than_the_closure_rounds_is_reported()
    {
        // 40 levels to a conditional property: the closure (32 rounds) does not reach it.
        var (_, failures) = Facts(PinOnP0, Chain(40, "9.13.0", conditionalLast: true));
        Assert.Contains(failures, f => f.File == "Directory.Build.props");
    }

    [Fact]
    public void K4_a_version_chain_longer_than_the_resolve_levels_is_reported_not_pinned_as_written()
    {
        // 10 unconditional levels: the closure settles, Resolve (8 levels) does not.
        var (facts, failures) = Facts(PinOnP0, Chain(10, "9.14.0", conditionalLast: false));
        Assert.Contains(failures, f => f.File == "src/Lib/Lib.csproj");
        Assert.NotEqual("9.14.0", facts.Pins.GetValueOrDefault("MudBlazor"));
    }

    [Fact]
    public void K4_control_short_chains_settle_with_no_failure()
    {
        var (facts, failures) = Facts(PinOnP0, Chain(7, "9.14.0", conditionalLast: false));
        Assert.Empty(failures);
        Assert.Equal("9.14.0", facts.Pins["MudBlazor"]);
        // A conditional end within the rounds is still the A2 failure, not the K-4 one.
        var (_, conditional) = Facts(PinOnP0, Chain(20, "9.13.0", conditionalLast: true));
        Assert.Contains(conditional, f => f.File == "Directory.Build.props" && f.Reason == "a condition on a property could not be evaluated");
    }
}
