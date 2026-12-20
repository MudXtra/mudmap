using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>security review FC-1 to FC-3: the condition of a member under #if, as one fixed server phrase.</summary>
public sealed class FrameworkConditionTests
{
    // The table reads net11.0: every NET5..11 _OR_GREATER symbol and NET11_0 are defined (ProjectFacts.Symbols).
    private static readonly string[] Net11 = ["RELEASE", "TRACE", "NET", "NETCOREAPP", "NET11_0",
        "NET5_0_OR_GREATER", "NET6_0_OR_GREATER", "NET7_0_OR_GREATER", "NET8_0_OR_GREATER", "NET9_0_OR_GREATER",
        "NET10_0_OR_GREATER", "NET11_0_OR_GREATER",
        // Defined here only so their branches are active: outside the recognised range or not a framework at all.
        "NET4_0_OR_GREATER", "MY_SECRET_SYMBOL"];

    private static Dictionary<string, string?> Read(string members)
    {
        var file = CSharpReader.ReadFile("namespace N;\npublic class C : Microsoft.AspNetCore.Components.ComponentBase\n{\n" + members + "\n}\n",
            "C.cs", "p", CSharpReader.Options(Net11), CancellationToken.None);
        return file.Types.Single().Properties.ToDictionary(p => p.Name, p => p.Framework);
    }

    [Theory]
    [InlineData("#if NET11_0_OR_GREATER", "net11.0 and later")]
    [InlineData("#if NET9_0_OR_GREATER", "net9.0 and later")]
    [InlineData("#if NET11_0", "net11.0 only")]
    [InlineData("#if !NET12_0_OR_GREATER", "before net12.0")]
    [InlineData("#if NET9_0_OR_GREATER && !NET12_0_OR_GREATER", "net9.0 and later, before net12.0")]
    [InlineData("#if NET8_0_OR_GREATER && NET9_0_OR_GREATER", "net9.0 and later")]
    // Everything else is the one fixed phrase (FC-2): no symbol, no part of the line.
    [InlineData("#if RELEASE", FrameworkCondition.Other)]
    [InlineData("#if !DEBUG", FrameworkCondition.Other)]
    [InlineData("#if NET9_0_OR_GREATER || NETSTANDARD2_0", FrameworkCondition.Other)]
    [InlineData("#if (NET9_0_OR_GREATER)", FrameworkCondition.Other)]
    [InlineData("#if !NETSTANDARD2_0", FrameworkCondition.Other)]
    [InlineData("#if !NET10_0", FrameworkCondition.Other)]
    [InlineData("#if NET4_0_OR_GREATER", FrameworkCondition.Other)]
    [InlineData("#if NET21_0_OR_GREATER || RELEASE", FrameworkCondition.Other)]
    [InlineData("#if NET11_0_OR_GREATER && RELEASE", FrameworkCondition.Other)]
    [InlineData("#if NET5_0_OR_GREATER && NET6_0_OR_GREATER && NET7_0_OR_GREATER && NET8_0_OR_GREATER && NET9_0_OR_GREATER", FrameworkCondition.Other)]
    [InlineData("#if true", FrameworkCondition.Other)]
    public void A_member_under_if_carries_its_phrase(string directive, string phrase)
    {
        var p = Read($"[Parameter] public int Before {{ get; set; }}\n{directive}\n[Parameter] public bool X {{ get; set; }}\n#endif\n[Parameter] public int After {{ get; set; }}");

        Assert.Equal(phrase, p["X"]);
        Assert.Null(p["Before"]);
        Assert.Null(p["After"]);
    }

    // FrameworkCondition.MaxDirectives, written out so this test also compiles against the code before K-3.
    private const int Limit = 10_000;

    private static string Directives(int fillers) =>
        "namespace N;\npublic class C : Microsoft.AspNetCore.Components.ComponentBase\n{\n"
        + string.Concat(Enumerable.Repeat("#pragma warning disable CS0169\n", fillers))
        + "#if NET10_0_OR_GREATER\n[Parameter] public bool Late { get; set; }\n#endif\n}\n";

    /// <summary>cross-review K-3: past the directive limit the file is not read (fail closed), never answered with a later
    /// member's condition lost; at the limit it is read whole.</summary>
    [Fact]
    public void K3_a_file_past_the_directive_limit_is_not_read()
    {
        // MaxDirectives - 1 fillers, then #if and #endif: one past the limit.
        Assert.Throws<SourceParseException>(() => CSharpReader.ReadFile(Directives(Limit - 1), "C.cs", "p",
            CSharpReader.Options(Net11), CancellationToken.None));
    }

    [Fact]
    public void K3_control_a_file_at_the_directive_limit_is_read_with_its_condition()
    {
        var file = CSharpReader.ReadFile(Directives(Limit - 2), "C.cs", "p", CSharpReader.Options(Net11), CancellationToken.None);
        Assert.Equal("net10.0 and later", file.Types.Single().Properties.Single(x => x.Name == "Late").Framework);
    }

    [Fact]
    public void A_net_symbol_with_digits_of_another_script_is_the_fixed_phrase_and_the_file_is_read()
    {
        // C# allows U+0661 in an identifier; the shape takes ASCII digits only (security review, recommended).
        const string Symbol = "NET\u0661\u0661_0_OR_GREATER";
        var file = CSharpReader.ReadFile("namespace N;\npublic class C : Microsoft.AspNetCore.Components.ComponentBase\n{\n#if " + Symbol
            + "\n[Parameter] public bool X { get; set; }\n#endif\n}\n", "C.cs", "p", CSharpReader.Options([.. Net11, Symbol]), CancellationToken.None);
        Assert.Equal(FrameworkCondition.Other, file.Types.Single().Properties.Single(x => x.Name == "X").Framework);
    }

    [Fact]
    public void Else_elif_and_nesting_combine_the_branches()
    {
        var p = Read("""
            #if NET12_0_OR_GREATER
            [Parameter] public int Never { get; set; }
            #else
            [Parameter] public int Else { get; set; }
            #endif
            #if NET12_0_OR_GREATER
            [Parameter] public int Never2 { get; set; }
            #elif NET9_0_OR_GREATER
            [Parameter] public int Elif { get; set; }
            #endif
            #if NET8_0_OR_GREATER
            #if !NET12_0_OR_GREATER
            [Parameter] public int Nested { get; set; }
            #endif
            [Parameter] public int Outer { get; set; }
            #endif
            #if DEBUG
            #else
            [Parameter] public int NotDebug { get; set; }
            #endif
            """);

        Assert.DoesNotContain("Never", p.Keys);
        Assert.Equal("before net12.0", p["Else"]);
        Assert.Equal("net9.0 and later, before net12.0", p["Elif"]);
        Assert.Equal("net8.0 and later, before net12.0", p["Nested"]);
        Assert.Equal("net8.0 and later", p["Outer"]);
        Assert.Equal(FrameworkCondition.Other, p["NotDebug"]);
    }

    [Fact]
    public void Every_phrase_is_short_ascii_server_text()
    {
        // FC-3: ASCII only, about 40 characters at most, and none of the source's characters.
        foreach (var phrase in new[] { "net20.0 and later, before net20.0", "net11.0 only", "before net5.0", FrameworkCondition.Other })
        {
            Assert.True(phrase.Length <= 41, phrase);
            Assert.True(phrase.All(c => c is >= ' ' and <= '~'), phrase);
        }
        var p = Read("#if MY_SECRET_SYMBOL\n[Parameter] public int X { get; set; }\n#endif");
        Assert.Equal(FrameworkCondition.Other, p["X"]);
    }

    [Fact]
    public void A_razor_code_block_member_under_if_carries_its_phrase()
    {
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj("net10.0;net11.0")),
            ("src/Lib/Link.razor", "@namespace Lib\n@code {\n#if NET11_0_OR_GREATER\n    [Parameter] public bool Relative { get; set; }\n#endif\n    [Parameter] public string? Href { get; set; }\n}"),
            ("LICENSE", TestRepo.MitText));

        var t = TestRepo.Build(dir, ["src/Lib"]);

        var ps = t.Components["Link"].Parameters.ToDictionary(x => x.Property.Name, x => x.Property.Framework);
        Assert.Equal("net11.0 and later", ps["Relative"]);
        Assert.Null(ps["Href"]);
    }

    [Fact]
    public void The_agent_text_lists_every_phrase_shape_the_server_writes()
    {
        // FC-5: the phrase list is in the agent-text golden; a new shape here fails until the agent text says it too.
        var text = System.Text.Encoding.UTF8.GetString(MudMaps.AgentText.AgentText.Golden(MudMaps.AgentText.AgentTextVariant.Full));
        foreach (var shape in FrameworkCondition.Shapes)
        {
            var example = shape.Replace("{n}", shape.Contains("{m}") ? "9" : "11", StringComparison.Ordinal).Replace("{m}", "11", StringComparison.Ordinal);
            if (shape == "net{n}.0 only") example = "net9.0 only";
            Assert.Contains("(" + example + ")", text, StringComparison.Ordinal);
        }
    }
}
