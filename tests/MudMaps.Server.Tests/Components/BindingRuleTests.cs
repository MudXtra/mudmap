using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The binding rule (cross-review F2), by kind: where the C# lookup rules do not give one answer among the tables,
/// the base stays unresolved and the class's name uncertain; where they do, the base binds to that type and no other.
/// Each kind has a decoy, a same-named class the reader could pick and the compiler would not.
/// </summary>
public sealed class BindingRuleTests
{
    private const string Decoy = "public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromDecoy { get; set; } }";

    private static ComponentTable Build(string source, IReadOnlyList<(string, ComponentTable)>? deps = null, string repo = "test/Lib") =>
        TestRepo.Build(TestRepo.Create(("src/L/L.csproj", TestRepo.Csproj()), ("src/L/A.cs", source), ("LICENSE", TestRepo.MitText)), ["src/L"], deps: deps, repo: repo);

    private static ComponentTable Dep(string repo, string source) =>
        TestRepo.Build(TestRepo.Create(("src/D/D.csproj", TestRepo.Csproj()), ("src/D/D.cs", source), ("LICENSE", TestRepo.MitText)), ["src/D"], repo: repo,
            version: "v1.0.0", commit: new string(repo.Length % 2 == 0 ? 'b' : 'c', 40));

    private static void Unresolved(ComponentTable t, string name)
    {
        Assert.DoesNotContain(name, t.Components.Keys);
        Assert.Contains(t.Unresolved, u => u.Type.Name == name);
    }

    private static string[] Params(ComponentTable t, string name) => t.Components[name].Parameters.Select(p => p.Property.Name).ToArray();

    // ---------------- Kinds that cannot be proven: unresolved, never the decoy ----------------

    [Fact]
    public void A_using_alias_for_the_base_name_is_not_bound_to_a_same_named_class_elsewhere()
    {
        var t = Build($$"""
            using Base = Other.ActualBase;
            namespace Decoys { {{Decoy}} }
            namespace App { public class ByAlias : Base { } }
            """);
        Unresolved(t, "ByAlias");
    }

    [Fact]
    public void A_using_alias_for_the_first_part_of_a_qualified_base_is_not_bound_to_a_local_namespace_of_that_name()
    {
        // In Current.Inner the alias wins over the outer namespace Current.Alias, as the compiler binds it.
        var t = Build($$"""
            namespace Current.Alias { {{Decoy}} }
            namespace Current.Inner
            {
                using Alias = Other.Namespace;
                public class ByNamespaceAlias : Alias.Base { }
            }
            """);
        Unresolved(t, "ByNamespaceAlias");
    }

    [Fact]
    public void An_extern_alias_qualified_base_is_not_bound_to_a_local_class()
    {
        var t = Build($$"""
            extern alias X;
            namespace App
            {
                {{Decoy}}
                public class ByExtern : X::Base { }
            }
            """);
        Unresolved(t, "ByExtern");
    }

    [Fact]
    public void A_global_qualified_simple_name_names_the_global_namespace_only()
    {
        var t = Build($$"""
            namespace App
            {
                {{Decoy}}
                public class ByGlobal : global::Base { }
            }
            """);
        Unresolved(t, "ByGlobal");

        // With a Base in the global namespace, global::Base is that one.
        var g = Build($$"""
            public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromGlobal { get; set; } }
            namespace App
            {
                {{Decoy}}
                public class ByGlobal : global::Base { }
            }
            """);
        Assert.Equal(["FromGlobal"], Params(g, "ByGlobal"));
    }

    [Fact]
    public void A_simple_name_is_not_bound_to_a_class_in_a_namespace_that_is_neither_enclosing_nor_imported()
    {
        var t = Build($$"""
            namespace Decoys { {{Decoy}} }
            namespace App { public class NotImported : Base { } }
            """);
        Unresolved(t, "NotImported");
    }

    [Fact]
    public void Two_imported_classes_of_the_same_name_are_ambiguous()
    {
        var t = Build($$"""
            using Decoys;
            using Others;
            namespace Decoys { {{Decoy}} }
            namespace Others { public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromOthers { get; set; } } }
            namespace App { public class Ambiguous : Base { } }
            """);
        Unresolved(t, "Ambiguous");
    }

    [Fact]
    public void The_same_class_name_in_two_pinned_repositories_is_ambiguous()
    {
        var one = Dep("dep/One", "namespace Shared; public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromOne { get; set; } }");
        var two = Dep("dep/Two2", "namespace Shared; public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromTwo { get; set; } }");
        var t = Build("using Shared;\nnamespace App { public class FromEither : Base { } }", [("One", one), ("Two", two)]);
        Unresolved(t, "FromEither");
    }

    [Fact]
    public void A_type_nested_in_a_generic_container_is_not_the_one_nested_in_the_non_generic_container_of_the_same_name()
    {
        var t = Build("""
            namespace Lib
            {
                public class Outer { public abstract class Inner : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Plain { get; set; } } }
                public class Outer<T> { public abstract class Inner : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int Generic { get; set; } } }
                public class ViaPlain : Outer.Inner { }
                public class ViaGeneric : Outer<int>.Inner { }
            }
            """);
        Assert.Equal(["Plain"], Params(t, "ViaPlain"));
        Assert.Equal(["Generic"], Params(t, "ViaGeneric"));
    }

    // ---------------- Kinds the rules prove: bound to that type, never the decoy ----------------

    [Fact]
    public void A_simple_name_binds_through_its_using_directive_not_to_a_class_it_does_not_import()
    {
        // Decoys sorts before Others: a guess by order would take the decoy.
        var t = Build($$"""
            using Others;
            namespace Decoys { {{Decoy}} }
            namespace Others { public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromOthers { get; set; } } }
            namespace App { public class Imported : Base { } }
            """);
        Assert.Equal(["FromOthers"], Params(t, "Imported"));
    }

    [Fact]
    public void A_class_of_the_declaring_repository_wins_over_a_pinned_one_of_the_same_name()
    {
        var dep = Dep("dep/One", "namespace Shared; public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromPin { get; set; } }");
        var t = Build("""
            using Shared;
            namespace Shared { public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromSource { get; set; } } }
            namespace App { public class Own : Base { } }
            """, [("One", dep)]);
        Assert.Equal(["FromSource"], Params(t, "Own"));
    }

    [Fact]
    public void A_global_using_or_an_msbuild_using_item_imports_for_every_file_of_the_project()
    {
        var dir = TestRepo.Create(
            ("src/L/L.csproj", TestRepo.Csproj(extra: """<ItemGroup><Using Include="Others" /></ItemGroup>""")),
            ("src/L/Globals.cs", "global using Thirds;"),
            ("src/L/A.cs", $$"""
                namespace Decoys { {{Decoy}} }
                namespace Others { public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromOthers { get; set; } } }
                namespace Thirds { public abstract class Third : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromThirds { get; set; } } }
                namespace App { public class ByItem : Base { } public class ByGlobal : Third { } }
                """), ("LICENSE", TestRepo.MitText));
        var t = TestRepo.Build(dir, ["src/L"]);
        Assert.Equal(["FromOthers"], Params(t, "ByItem"));
        Assert.Equal(["FromThirds"], Params(t, "ByGlobal"));
    }

    [Fact]
    public void A_razor_inherits_binds_through_the_files_and_imports_using_lines()
    {
        var dir = TestRepo.Create(("src/L/L.csproj", TestRepo.Csproj()),
            ("src/L/Bases.cs", $$"""
                namespace Decoys { {{Decoy}} }
                namespace Others { public abstract class Base : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int FromOthers { get; set; } } }
                """),
            ("src/L/_Imports.razor", "@using Others\n"),
            ("src/L/Page.razor", "@inherits Base\n<p>x</p>\n"),
            ("LICENSE", TestRepo.MitText));
        var t = TestRepo.Build(dir, ["src/L"]);
        Assert.Equal(["FromOthers"], Params(t, "Page"));
    }
}
