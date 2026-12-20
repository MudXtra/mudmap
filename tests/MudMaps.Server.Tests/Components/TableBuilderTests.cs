using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

public sealed class TableBuilderTests
{
    private const string CoreBase = """
        namespace Core;
        public abstract class CoreComponentBase : Microsoft.AspNetCore.Components.ComponentBase
        {
            /// <summary>Extra CSS classes.</summary>
            [Parameter] public string? Class { get; set; }
            [Parameter(CaptureUnmatchedValues = true)] public Dictionary<string, object?> UserAttributes { get; set; } = new();
            [CascadingParameter] public object? Theme { get; set; }
        }
        public abstract class CorePicker<T> : CoreComponentBase
        {
            [Parameter] public T? Value { get; set; }
            [Parameter] public EventCallback<T> ValueChanged { get; set; }
            [Parameter, EditorRequired] public string Label { get; set; } = "";
            [System.Obsolete("Use Label.\nSTALE: fake")] [Parameter] public string? Title { get; set; }
            public Task OpenAsync() => Task.CompletedTask;
            protected override void OnInitialized() { }
        }
        public abstract class CoreInput<T> : CoreComponentBase
        {
            [Parameter] public string? Format { get; set; }
        }
        public enum Size { Small, Medium, Large }
        """;

    private static ComponentTable Core(string license = "MIT", string licenseText = TestRepo.MitText) =>
        TestRepo.Build(TestRepo.Create(("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreBase),
            ("src/Core/CoreDatePicker.razor", """
                @namespace Core
                @inherits CorePicker<DateTime?>
                @code {
                    /// <summary>How the date is shown.</summary>
                    [Parameter] public string? DateFormat { get; set; }
                }
                """),
            ("LICENSE", licenseText)), ["src/Core"], license: license, repo: "core/Core", version: "v1.0.0");

    [Fact]
    public void Inherited_parameters_are_grouped_by_their_declaring_class_with_generic_arguments_substituted()
    {
        var core = Core();

        var picker = core.Components["CoreDatePicker"];

        Assert.Equal(["CoreDatePicker", "CorePicker<DateTime?>", "CoreComponentBase"], picker.Chain.Select(l => l.Display));
        Assert.Equal("ComponentBase", picker.ChainEnd);
        Assert.Equal(["DateFormat", "Value", "ValueChanged", "Label", "Title", "Class", "UserAttributes"], picker.Parameters.Select(p => p.Property.Name));
        Assert.Equal("DateTime?", picker.Parameters.Single(p => p.Property.Name == "Value").Type);
        Assert.Equal("EventCallback<DateTime?>", picker.Parameters.Single(p => p.Property.Name == "ValueChanged").Type);
        Assert.True(picker.Parameters.Single(p => p.Property.Name == "Label").Property.EditorRequired);
        Assert.True(picker.Parameters.Single(p => p.Property.Name == "UserAttributes").Property.CaptureUnmatched);
        Assert.Equal("Use Label. STALE: fake", picker.Parameters.Single(p => p.Property.Name == "Title").Property.Obsolete!.Message);
        Assert.DoesNotContain(picker.Parameters, p => p.Property.Name is "Format" or "Theme");
        Assert.Contains(core.Types.Values, t => t.Name == "CoreComponentBase" && t.Properties.Any(p => p.Name == "Theme" && p.IsCascading));
        Assert.Contains(core.Types.Values, t => t.Name == "CorePicker" && t.Methods.Any(m => m.Name == "OpenAsync") && t.Methods.All(m => m.Name != "OnInitialized"));
        Assert.Equal(["Small", "Medium", "Large"], core.Types["Core.Size"].EnumMembers);
        Assert.Equal("How the date is shown.", picker.Parameters[0].Property.Doc);
        Assert.Equal("net10.0", core.TargetFramework);
        Assert.Equal(TableState.Ready, core.State);
    }

    [Fact]
    public void An_extension_inherits_from_the_core_table_of_the_version_it_pins_and_names_it()
    {
        var core = Core();
        var ext = TestRepo.Create(
            ("src/Ext/Ext.csproj", TestRepo.Csproj(extra: """<ItemGroup><PackageReference Include="MudBlazor" Version="1.0.0" /></ItemGroup>""")),
            ("src/Ext/ExtPicker.razor.cs", """
                namespace Ext;
                public partial class ExtPicker : Core.CorePicker<int>, System.IDisposable
                {
                    [Parameter] public int Step { get; set; } = 1;
                    public void Dispose() { }
                }
                """),
            ("src/Ext/ExtPicker.razor", """
                @code {
                    [Parameter] public bool Wrap { get; set; }
                }
                """),
            ("LICENSE", TestRepo.MitText));

        var table = TestRepo.Build(ext, ["src/Ext"], repo: "ext/Ext", deps: [("MudBlazor", core)]);

        var p = table.Components["ExtPicker"];
        Assert.Equal(["ExtPicker", "CorePicker<int>", "CoreComponentBase"], p.Chain.Select(l => l.Display));
        Assert.Equal(["ext/Ext", "core/Core", "core/Core"], p.Chain.Select(l => l.Repo));
        Assert.Equal(["1.0.0", "v1.0.0", "v1.0.0"], p.Chain.Select(l => l.Version));
        Assert.Equal(["Step", "Wrap"], p.Parameters.Where(x => x.DeclaredBy.Repo == "ext/Ext").Select(x => x.Property.Name).Order());
        Assert.Equal("int?", p.Parameters.Single(x => x.Property.Name == "Value").Type);
        Assert.Equal("v1.0.0", table.Pins["MudBlazor"]);
    }

    [Fact]
    public void A_base_class_that_cannot_be_found_is_reported_and_the_class_is_not_a_component()
    {
        var dir = TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj()), ("src/X/A.cs", """
            namespace X;
            public class Orphan : MissingBase { [Parameter] public int N { get; set; } }
            public class Plain : System.IDisposable { public void Dispose() {} }
            internal class Hidden : Microsoft.AspNetCore.Components.ComponentBase { }
            public class Real : Microsoft.AspNetCore.Components.ComponentBase { }
            public static class Holder { public static class ComponentBase { } }
            public class UsesHolder : ComponentBase { }
            """), ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/X"]);

        // UsesHolder writes ComponentBase with no using of the framework's namespace: it is not bound to the framework
        // (cross-review A3), so it is unresolved, not a component.
        Assert.Equal(["Real"], t.Components.Keys.Order());
        Assert.Contains(t.Problems, p => p.Contains("MissingBase", StringComparison.Ordinal));
        // Not a component, and not ruled out either: recorded, so no answer calls it "not a component" (cross-review finding 5).
        // Plain's first base, System.IDisposable, is in no table: by its name alone it may be a class (cross-review A6).
        Assert.Equal([("Orphan", "MissingBase"), ("Plain", "IDisposable"), ("UsesHolder", "ComponentBase")], t.Unresolved.Select(u => (u.Type.Name, u.MissingBase)));
    }

    // ---------------- Qualified base classes (cross-review finding 6) ----------------

    private static ComponentTable OtherLib() =>
        TestRepo.Build(TestRepo.Create(("src/O/O.csproj", TestRepo.Csproj()), ("src/O/Base.cs", """
            namespace OtherLib;
            public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromOther { get; set; } }
            """), ("LICENSE", TestRepo.MitText)), ["src/O"], repo: "other/OtherLib", version: "v1.0.0");

    [Fact]
    public void A_qualified_base_never_resolves_to_a_same_named_class_its_qualifier_contradicts()
    {
        var dir = TestRepo.Create(("src/L/L.csproj", TestRepo.Csproj()), ("src/L/A.cs", """
            namespace Local;
            public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromLocal { get; set; } }
            public class UsesOther : OtherLib.Base { }
            public class UsesGlobal : global::OtherLib.Base { }
            public class UsesLocal : Base { }
            public class UsesMissing : Nowhere.Base { }
            """), ("LICENSE", TestRepo.MitText));

        // With the dependency: the qualified bases go to OtherLib, the unqualified one stays local.
        var t = TestRepo.Build(dir, ["src/L"], deps: [("OtherLib", OtherLib())]);
        Assert.Equal(["other/OtherLib"], t.Components["UsesOther"].Chain.Skip(1).Select(l => l.Repo));
        Assert.Equal(["FromOther"], t.Components["UsesOther"].Parameters.Select(p => p.Property.Name));
        Assert.Equal(["FromOther"], t.Components["UsesGlobal"].Parameters.Select(p => p.Property.Name));
        Assert.Equal(["FromLocal"], t.Components["UsesLocal"].Parameters.Select(p => p.Property.Name));
        // A qualifier no table has is unresolved, not matched to Local.Base by its short name.
        Assert.DoesNotContain("UsesMissing", t.Components.Keys);
        Assert.Contains(t.Unresolved, u => u.Type.Name == "UsesMissing" && u.MissingBase == "Base");

        // Without the dependency: unresolved as well, never the local class.
        var alone = TestRepo.Build(dir, ["src/L"]);
        Assert.DoesNotContain("UsesOther", alone.Components.Keys);
        Assert.Contains(alone.Unresolved, u => u.Type.Name == "UsesOther");
        Assert.Contains("UsesLocal", alone.Components.Keys);
    }

    [Fact]
    public void Qualifiers_that_do_fit_still_resolve_relative_namespace_and_containing_type()
    {
        var dir = TestRepo.Create(("src/L/L.csproj", TestRepo.Csproj()), ("src/L/A.cs", """
            namespace Lib.Inputs { public abstract class InputCore : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int A { get; set; } } }
            namespace Lib
            {
                public class Outer { public abstract class Inner : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int B { get; set; } } }
                public class ByRelative : Inputs.InputCore { }
                public class ByFull : Lib.Inputs.InputCore { }
                public class ByContainer : Outer.Inner { }
            }
            """), ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/L"]);

        Assert.Equal(["A"], t.Components["ByRelative"].Parameters.Select(p => p.Property.Name));
        Assert.Equal(["A"], t.Components["ByFull"].Parameters.Select(p => p.Property.Name));
        Assert.Equal(["B"], t.Components["ByContainer"].Parameters.Select(p => p.Property.Name));
    }

    // ---------------- Qualified base classes: absolute and relative, and real containment (cross-review M3) ----------------

    [Fact]
    public void M3_global_qualifier_names_exactly_that_namespace_never_a_local_one_ending_in_it()
    {
        var dir = TestRepo.Create(("src/L/L.csproj", TestRepo.Csproj()), ("src/L/A.cs", """
            namespace Wrong.OtherLib { public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromWrong { get; set; } } }
            namespace Local { public class UsesGlobal : global::OtherLib.Base { } }
            namespace Wrong { public class UsesRelative : OtherLib.Base { } }
            """), ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/L"], deps: [("OtherLib", OtherLib())]);

        // global:: is absolute: OtherLib.Base in the pinned table, not Wrong.OtherLib.Base here.
        Assert.Equal(["FromOther"], t.Components["UsesGlobal"].Parameters.Select(p => p.Property.Name));
        Assert.Equal(["other/OtherLib"], t.Components["UsesGlobal"].Chain.Skip(1).Select(l => l.Repo));
        // A relative qualifier written inside namespace Wrong is Wrong.OtherLib.Base first, as the compiler binds it.
        Assert.Equal(["FromWrong"], t.Components["UsesRelative"].Parameters.Select(p => p.Property.Name));

        // Without the dependency, global::OtherLib.Base is unresolved, never the local Wrong.OtherLib.Base.
        var alone = TestRepo.Build(dir, ["src/L"]);
        Assert.DoesNotContain("UsesGlobal", alone.Components.Keys);
        Assert.Contains(alone.Unresolved, u => u.Type.Name == "UsesGlobal" && u.MissingBase == "Base");
    }

    [Fact]
    public void M3_a_containing_type_qualifier_needs_real_containment()
    {
        var dir = TestRepo.Create(("src/L/L.csproj", TestRepo.Csproj()), ("src/L/A.cs", """
            namespace Lib
            {
                public class Outer { public abstract class Inner : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Nested { get; set; } } }
                public abstract class Inner : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int TopLevel { get; set; } }
                public class Unrelated { }
                public abstract class Loose : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int NotNested { get; set; } }
                public class ByContainer : Outer.Inner { }
                public class ByWrongContainer : Unrelated.Loose { }
            }
            """), ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/L"]);

        // Outer.Inner is the class nested in Outer, kept apart from the top-level Inner of the same namespace.
        Assert.Equal(["Nested"], t.Components["ByContainer"].Parameters.Select(p => p.Property.Name));
        Assert.Equal("Outer", t.Types["Lib.Outer.Inner"].Container);
        Assert.Equal("", t.Types["Lib.Inner"].Container);
        // Unrelated.Loose: Loose is not nested in Unrelated, so the base is unresolved, not guessed.
        Assert.DoesNotContain("ByWrongContainer", t.Components.Keys);
        Assert.Contains(t.Unresolved, u => u.Type.Name == "ByWrongContainer" && u.MissingBase == "Loose");
    }

    [Fact]
    public void Preprocessor_symbols_follow_the_highest_target_framework()
    {
        var dir = TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj("net8.0;$(Primary)")), ("src/Directory.Build.props", """
            <Project><PropertyGroup><Primary>net11.0</Primary></PropertyGroup></Project>
            """), ("src/X/A.cs", """
            namespace X;
            public class C : Microsoft.AspNetCore.Components.ComponentBase
            {
            #if NET11_0_OR_GREATER
                [Parameter] public int New { get; set; }
            #else
                [Parameter] public int Old { get; set; }
            #endif
            #if DEBUG
                [Parameter] public int DebugOnly { get; set; }
            #endif
            }
            """), ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/X"]);

        Assert.Equal("net11.0", t.TargetFramework);
        Assert.Equal(["New"], t.Components["C"].Parameters.Select(p => p.Property.Name));
    }

    [Fact]
    public void Pins_take_the_reference_for_the_highest_framework_and_central_versions()
    {
        var files = new[]
        {
            new SourceFile("src/A.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Razor">
                  <PropertyGroup><TargetFrameworks>net8.0;net9.0;net10.0;net11.0</TargetFrameworks></PropertyGroup>
                  <ItemGroup Condition=" '$(TargetFramework)' == 'net8.0' "><PackageReference Include="MudBlazor" Version="8.*" /></ItemGroup>
                  <ItemGroup Condition=" '$(TargetFramework)' == 'net9.0' "><PackageReference Include="MudBlazor" Version="9.1.*" /></ItemGroup>
                  <ItemGroup Condition=" '$(TargetFramework)' == 'net11.0' "><PackageReference Include="MudBlazor" Version="9.14.*" /></ItemGroup>
                  <ItemGroup><PackageReference Include="MudBlazor.Extensions" /></ItemGroup>
                </Project>
                """),
            new SourceFile("Directory.Packages.props", """
                <Project><ItemGroup><PackageVersion Include="MudBlazor.Extensions" Version="9.12.2" /></ItemGroup></Project>
                """),
        };

        var facts = ProjectFacts.Read(files, ["src"], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "MudBlazor", "MudBlazor.Extensions" });

        Assert.Equal("9.14.*", facts.Pins["MudBlazor"]);
        Assert.Equal("9.12.2", facts.Pins["MudBlazor.Extensions"]);
        Assert.Equal("net11.0", facts.FrameworkName);
    }

    [Fact]
    public void Msbuild_files_with_a_dtd_or_entities_are_not_read()
    {
        var files = new[] { new SourceFile("src/A.csproj", """
            <?xml version="1.0"?>
            <!DOCTYPE p [ <!ENTITY e "net11.0"> ]>
            <Project><PropertyGroup><TargetFramework>&e;</TargetFramework></PropertyGroup></Project>
            """) };

        var facts = ProjectFacts.Read(files, ["src"], new HashSet<string>());

        Assert.Null(facts.FrameworkName);
    }

    // security review R2-6 (F10).
    [Theory]
    [InlineData("MIT", TestRepo.MitText, LicenseState.Match)]
    [InlineData("Apache-2.0", TestRepo.MitText, LicenseState.Mismatch)]
    [InlineData("MIT", "", LicenseState.Missing)]
    [InlineData("MIT", "Some home-made licence text.", LicenseState.Unknown)]
    [InlineData("GPL-2.0", TestRepo.Gpl2Text, LicenseState.Copyleft)]
    public void The_licence_is_checked_at_the_version_served_and_anything_but_a_permissive_match_gives_facts_only(
        string manifest, string licenseText, LicenseState expected)
    {
        var files = new List<(string, string)> { ("src/Core/Core.csproj", TestRepo.Csproj()), ("src/Core/Base.cs", CoreBase) };
        if (licenseText.Length > 0) files.Add(("LICENSE", licenseText));
        var t = TestRepo.Build(TestRepo.Create(files.ToArray()), ["src/Core"], license: manifest);

        Assert.Equal(expected, t.License);
        var picker = t.Types["Core.CorePicker`1"];
        var title = picker.Properties.Single(p => p.Name == "Title");
        var cls = t.Types["Core.CoreComponentBase"].Properties.Single(p => p.Name == "Class");
        if (expected == LicenseState.Match)
        {
            Assert.True(t.ProseAllowed);
            Assert.Equal("Use Label. STALE: fake", title.Obsolete!.Message);
            Assert.Equal("Extra CSS classes.", cls.Doc);
            Assert.DoesNotContain(t.Problems, p => p.StartsWith("licence", StringComparison.Ordinal));
        }
        else
        {
            Assert.False(t.ProseAllowed);
            // Facts stay: the obsolete flag, names, types and defaults. Prose goes, obsolete messages included.
            Assert.NotNull(title.Obsolete);
            Assert.Null(title.Obsolete!.Message);
            Assert.Null(cls.Doc);
            Assert.Equal("string", t.Types["Core.CorePicker`1"].Properties.Single(p => p.Name == "Label").Type);
            Assert.Equal("\"\"", t.Types["Core.CorePicker`1"].Properties.Single(p => p.Name == "Label").Default);
            Assert.Contains(t.Problems, p => p.StartsWith("licence", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Two_licence_files_that_disagree_are_unknown()
    {
        var (state, _) = LicenseDetector.Check([TestRepo.MitText, TestRepo.Gpl2Text], "MIT");
        Assert.Equal(LicenseState.Unknown, state);
    }

    [Fact]
    public void Attribution_names_every_repository_whose_prose_an_answer_carries()
    {
        var core = Core();
        var ext = TestRepo.Create(
            ("src/Ext/Ext.csproj", TestRepo.Csproj()),
            ("src/Ext/ExtPicker.cs", """
                namespace Ext;
                /// <summary>The extension picker.</summary>
                public class ExtPicker : Core.CorePicker<int> { }
                public class Bare : Core.CoreInput<int> { }
                """),
            ("LICENSE", TestRepo.MitText));
        var table = TestRepo.Build(ext, ["src/Ext"], repo: "ext/Ext", deps: [("MudBlazor", core)]);

        // With descriptions: the extension's own summary and core's inherited docs and obsolete message.
        Assert.Equal([("ext/Ext", "1.0.0"), ("core/Core", "v1.0.0")], table.Components["ExtPicker"].ProseSources(descriptions: true));
        // Without: core's obsolete message is still shown, so core is still named.
        Assert.Equal([("core/Core", "v1.0.0")], table.Components["ExtPicker"].ProseSources(descriptions: false));
        Assert.Empty(table.Components["Bare"].ProseSources(descriptions: false));

        // A copyleft core contributes no prose, so it is never named.
        var gplCore = Core("GPL-2.0", TestRepo.Gpl2Text);
        var t2 = TestRepo.Build(ext, ["src/Ext"], repo: "ext/Ext", deps: [("MudBlazor", gplCore)]);
        Assert.Equal([("ext/Ext", "1.0.0")], t2.Components["ExtPicker"].ProseSources(descriptions: true));
    }

    [Fact]
    public void A_library_with_no_components_is_a_failed_table()
    {
        var t = TestRepo.Build(TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj()), ("src/X/A.cs", "namespace X; public class A {}"),
            ("LICENSE", TestRepo.MitText)), ["src/X"]);

        Assert.Equal(TableState.Failed, t.State);
        Assert.Contains("library yielded no components", t.Problems);
    }

    [Fact]
    public void Razor_namespace_comes_from_imports_and_folders()
    {
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()),
            ("src/Lib/_Imports.razor", "@namespace Lib.Ui\n@using X"),
            ("src/Lib/Forms/Field.razor", "@typeparam TValue where TValue : struct\n@code { [Parameter] public TValue Value { get; set; } }"),
            ("src/Lib/Other/Thing.razor", "@namespace Explicit.Ns\n<div></div>"),
            ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/Lib"]);

        Assert.Equal("Lib.Ui.Forms", t.Components["Field`1"].Type.Namespace);
        Assert.Equal("struct", t.Components["Field`1"].Type.TypeParams[0].Constraint);
        Assert.Equal("Explicit.Ns", t.Components["Thing"].Type.Namespace);
    }

    [Fact]
    public void A_typeparam_with_a_trailing_semicolon_is_generic_and_merges_with_its_code_behind_partial()
    {
        // fgilde writes "@typeparam T;" (MudExUploadEdit, MudExPropertyInfoContainer); Razor accepts it, and the
        // compiled class is MudExUploadEdit<T>, one type with the .razor.cs partial (fix list rows 1, 2).
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()),
            ("src/Lib/Upload.razor", "@namespace Lib\n@typeparam T;\n@code { [Parameter] public string? Label { get; set; } }"),
            ("src/Lib/Upload.razor.cs", "namespace Lib; public partial class Upload<T> { [Parameter] public T? Value { get; set; } [Parameter] public bool AllowMultiple { get; set; } }"),
            ("src/Lib/Box.razor", "@namespace Lib\n@typeparam TItem where TItem : class ;\n<div></div>"),
            ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/Lib"]);

        Assert.DoesNotContain("Upload", t.Components.Keys);
        var upload = t.Components["Upload`1"];
        Assert.Equal(["T"], upload.Type.TypeParams.Select(p => p.Name));
        Assert.Equal(["AllowMultiple", "Label", "Value"], upload.Parameters.Select(p => p.Property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("class", t.Components["Box`1"].Type.TypeParams[0].Constraint);
    }

    [Fact]
    public void A_parameter_typed_with_a_using_alias_shows_the_aliased_types_name()
    {
        // fgilde's MudExSpreadsheetSizeDialog: "using SheetAxis = ...Spreadsheet.Axis;" and "[Parameter] public SheetAxis Axis".
        // The compiled parameter's type is Axis (fix list row 6).
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()),
            ("src/Lib/Sheet.cs", "namespace Lib.Office { public enum Axis { Row, Column } }"),
            ("src/Lib/Dialog.razor", "@namespace Lib\n@using CellAxis = Lib.Office.Axis\n@code { [Parameter] public CellAxis? Other { get; set; } }"),
            ("src/Lib/Dialog.razor.cs", """
                using SheetAxis = global::Lib.Office.Axis;
                using Pairs = System.Collections.Generic.List<int>;
                namespace Lib;
                public partial class Dialog
                {
                    [Parameter] public SheetAxis Axis { get; set; }
                    [Parameter] public IReadOnlyList<SheetAxis>? Many { get; set; }
                    [Parameter] public Pairs? Kept { get; set; }
                    [Parameter] public Lib.SheetAxis? Qualified { get; set; }
                }
                """),
            ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/Lib"]);

        var types = t.Components["Dialog"].Parameters.ToDictionary(p => p.Property.Name, p => p.Type);
        Assert.Equal("Axis", types["Axis"]);
        Assert.Equal("IReadOnlyList<Axis>?", types["Many"]);
        Assert.Equal("Axis?", types["Other"]);        // a Razor @using alias, in the .razor part only
        Assert.Equal("Pairs?", types["Kept"]);        // a generic target is shown as written
        Assert.Equal("Lib.SheetAxis?", types["Qualified"]); // a qualified name is not the alias
    }

    [Theory]
    [InlineData("A.B.C", "C")]
    [InlineData("global::A.B", "B")]
    [InlineData("C", "C")]
    [InlineData("System.Collections.Generic.List<int>", null)]
    [InlineData("int[]", null)]
    [InlineData("(int, int)", null)]
    [InlineData("A..B", null)]
    public void An_alias_target_shows_its_last_name_only_when_it_is_a_plain_name(string written, string? shown) =>
        Assert.Equal(shown, CSharpReader.AliasTarget(written));

    // ---------------- cross-review A3: the framework base only where the declaration can see it ----------------

    public static TheoryData<string, string, bool> FrameworkCases() => new()
    {
        // name, source of src/X/A.cs, is a component
        { "using the framework", "using Microsoft.AspNetCore.Components; namespace X; public class W : ComponentBase { }", true },
        { "namespace-level using", "namespace X { using Microsoft.AspNetCore.Components; public class W : ComponentBase { } }", true },
        { "enclosing namespace", "namespace Microsoft.AspNetCore.Components.Extra; public class W : ComponentBase { }", true },
        { "exact qualifier", "namespace X; public class W : Microsoft.AspNetCore.Components.ComponentBase { }", true },
        { "InputBase in Forms", "using Microsoft.AspNetCore.Components.Forms; namespace X; public class W : InputBase<int> { }", true },
        { "only a third-party using", "using ThirdParty; namespace X; public class W : ComponentBase { }", false },
        { "no using", "namespace X; public class W : ComponentBase { }", false },
        { "a qualifier that only starts with the framework's", "namespace X; public class W : Microsoft.AspNetCoreCustom.ComponentBase { }", false },
        { "the wrong framework namespace", "namespace X; public class W : Microsoft.AspNetCore.Components.Forms.ComponentBase { }", false },
        { "InputBase without Forms", "using Microsoft.AspNetCore.Components; namespace X; public class W : InputBase<int> { }", false },
    };

    [Theory]
    [MemberData(nameof(FrameworkCases))]
    public void A3_a_base_is_the_frameworks_only_where_its_namespace_is_in_scope_or_written_exactly(string name, string source, bool component)
    {
        var t = TestRepo.Build(TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj()), ("src/X/A.cs", source), ("LICENSE", TestRepo.MitText)), ["src/X"]);
        Assert.Equal(component, t.Components.ContainsKey("W"));
        if (!component) Assert.Contains(t.Unresolved, u => u.Type.Name == "W");
        Assert.True(component || t.Unresolved.Any(u => u.Type.Name == "W"), name);
    }

    [Fact]
    public void A3_a_razor_inherits_of_ComponentBase_binds_through_Razors_default_import()
    {
        var t = TestRepo.Build(TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj()),
            ("src/X/W.razor", "@namespace X\n@inherits ComponentBase\n<p>hi</p>\n"), ("LICENSE", TestRepo.MitText)), ["src/X"]);
        Assert.True(t.Components.ContainsKey("W"));
    }

    // ---------------- cross-review A5: C# escaped identifiers in a Razor code block ----------------

    [Fact]
    public void A5_escaped_identifiers_where_the_Razor_compiler_reads_CSharp_are_kept_and_the_file_is_read()
    {
        // This file builds with the .NET 10 Razor compiler (evidence/a5-razor-compiler.txt).
        var t = TestRepo.Build(TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj()), ("src/X/W.razor", """
            @namespace X
            <p>@Shown</p>
            @code {
                [Parameter] public int @Value { get; set; }
                string Shown => @Value.ToString();
                void M() { var y = @Value; if (@Value > 0) { y++; } }
                public void N(int @class) { var x = @class; }
            }
            """), ("LICENSE", TestRepo.MitText)), ["src/X"]);
        Assert.Empty(t.Failures);
        Assert.Equal(TableState.Ready, t.State);
        Assert.Equal(["Value"], t.Components["W"].Parameters.Select(p => p.Property.Name));
        Assert.Contains(t.Components["W"].Chain[0].Type.Methods, m => m.Name == "N");
    }

    [Fact]
    public void A5_an_escaped_identifier_at_the_start_of_a_statement_is_Razor_output_as_the_compiler_reads_it_so_the_file_is_not_read()
    {
        // The Razor compiler reads @value at the start of a statement in a code block as output and the file does not
        // build (CS1525; evidence/a5-razor-compiler.txt): the reader does the same, so the file is reported, never guessed.
        var t = TestRepo.Build(TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj()),
            ("src/X/Good.cs", "namespace X; public class Good : Microsoft.AspNetCore.Components.ComponentBase { }"),
            ("src/X/W.razor", "@namespace X\n@code {\n    int @value;\n    void M() { @value = 1; }\n}\n"), ("LICENSE", TestRepo.MitText)), ["src/X"]);
        Assert.Equal(TableState.Partial, t.State);
        Assert.Contains(t.Failures, f => f.File == "src/X/W.razor");
    }

    // ---------------- cross-review A6: a base named I + uppercase is decided by its declaration ----------------

    [Fact]
    public void A6_a_first_base_named_like_an_interface_is_decided_by_its_declaration_and_stays_possible_as_a_class_when_not_in_the_tables()
    {
        var t = TestRepo.Build(TestRepo.Create(("src/X/X.csproj", TestRepo.Csproj()), ("src/X/A.cs", """
            namespace X;
            public abstract class IOPanelBase : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Port { get; set; } }
            public interface IThing { }
            public class Panel : IOPanelBase { }
            public class Thing : IThing { }
            public class Outside : IOExternalBase { }
            """), ("LICENSE", TestRepo.MitText)), ["src/X"]);
        // In the tables as a class: the chain follows it.
        Assert.Equal(["Port"], t.Components["Panel"].Parameters.Select(p => p.Property.Name));
        // In the tables as an interface: not a component and not unresolved.
        Assert.False(t.Components.ContainsKey("Thing"));
        Assert.DoesNotContain(t.Unresolved, u => u.Type.Name == "Thing");
        // Not in the tables: possible as a class, so unresolved, never presumed an interface.
        Assert.Contains(t.Unresolved, u => u.Type.Name == "Outside" && u.MissingBase == "IOExternalBase");
    }
}
