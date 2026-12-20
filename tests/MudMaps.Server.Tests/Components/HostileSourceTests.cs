using System.Diagnostics;
using System.Text;
using MudMaps.Server.Components;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// security review R2-1 (F2): a hostile source file fails only its own file. Each fixture is built next to a good
/// component; the good one must survive, the build must finish within the per-file timeout, and the process must too.
/// </summary>
public sealed class HostileSourceTests
{
    private const string Good = """
        namespace Lib;
        public class GoodOne : Microsoft.AspNetCore.Components.ComponentBase
        {
            [Parameter] public int Kept { get; set; }
        }
        """;

    private static readonly TimeSpan FileTimeout = TimeSpan.FromSeconds(10);

    public static TheoryData<string, string> Fixtures() => new()
    {
        { "deep-parens.cs", DeepParens(100_000) },
        { "deep-ternary.cs", DeepTernary(100_000) },
        { "deep-unary.cs", "namespace Lib; public class DeepUnary : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int X { get; set; } = " + string.Concat(Enumerable.Repeat("- ", 100_000)) + "1; }" },
        { "unbalanced.razor", "@code {\n" + new string('{', 100_000) + "\n}" },
        { "single-line.cs", SingleLine(2 * 1024 * 1024) },
        { "unterminated.cs", "namespace Lib; public class Unterminated : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public string S { get; set; } = \"never closed" },
        { "unterminated-block.razor", "@code { [Parameter] public int A { get; set; } /* never closed" },
    };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task A_hostile_file_fails_only_itself(string name, string text)
    {
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Good.cs", Good), ("src/Lib/" + name, text), ("LICENSE", TestRepo.MitText));
        var limits = new ParseLimits(2 * 1024 * 1024, 256, FileTimeout);

        var sw = Stopwatch.StartNew();
        var table = await TestRepo.BuildOnParseThread(dir, ["src/Lib"], limits);
        sw.Stop();

        Assert.True(sw.Elapsed < FileTimeout, $"{name}: {sw.Elapsed.TotalMilliseconds:F0} ms");
        Assert.True(table.Components.ContainsKey("GoodOne"), name);
        Assert.Equal(["Kept"], table.Components["GoodOne"].Parameters.Select(p => p.Property.Name));
        Assert.All(table.Failures, f => Assert.Equal("src/Lib/" + name, f.File));
        // Reasons are fixed text, never upstream text or an exception message.
        Assert.All(table.Failures, f => Assert.Contains(f.Reason, new[]
        {
            "nested too deeply", "timed out", "could not be read", "over the per-file size cap",
            "a code block never closes or nests too deeply", "could not be parsed",
        }));
    }

    [Theory]
    [InlineData("deep-parens.cs")]
    [InlineData("unbalanced.razor")]
    [InlineData("unterminated-block.razor")]
    public async Task Hostile_files_the_guard_refuses_are_recorded_as_failures(string name)
    {
        var text = Fixtures().Single(f => (string)f[0] == name)[1]!.ToString()!;
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Good.cs", Good), ("src/Lib/" + name, text), ("LICENSE", TestRepo.MitText));

        var table = await TestRepo.BuildOnParseThread(dir, ["src/Lib"]);

        Assert.Single(table.Failures);
        Assert.Equal(TableState.Partial, table.State);
    }

    [Fact]
    public async Task A_2_MiB_single_line_file_is_read_within_the_timeout_and_one_byte_more_is_refused()
    {
        var ok = SingleLine(2 * 1024 * 1024);
        var over = ok + " ";
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Good.cs", Good), ("src/Lib/Big.cs", ok),
            ("src/Lib/Bigger.cs", over.Replace("class Big ", "class Bigger ", StringComparison.Ordinal)), ("LICENSE", TestRepo.MitText));

        var table = await TestRepo.BuildOnParseThread(dir, ["src/Lib"]);

        Assert.True(table.Components.ContainsKey("Big"));
        var def = table.Components["Big"].Parameters.Single().Property.Default!;
        Assert.StartsWith("1 + 1 + 1", def);
        Assert.EndsWith("…", def);
        Assert.True(def.Length <= UpstreamText.DefaultCap);
        Assert.Equal([new FileFailure("src/Lib/Bigger.cs", "over the per-file size cap")], table.Failures);
    }

    [Fact]
    public void Braces_inside_comments_and_literals_do_not_end_a_razor_code_block()
    {
        const string razor = """"
            <div>@("}")</div>
            @* } a razor comment with a brace *@
            @code {
                string a = "}";
                string b = @"}"" }";
                string c = $"{"}"}{{";
                string d = $@"{a}}}";
                string e = $$$$"""
                    }}}
                    """;
                char f = '}';
                /* } block comment */
                // } line comment
                [Parameter] public int AfterTheTraps { get; set; }
            }
            <p>{ markup brace after the block</p>
            @code {
                [Parameter] public int SecondBlock { get; set; }
            }
            """";
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Tricky.razor", razor), ("LICENSE", TestRepo.MitText));

        var table = TestRepo.Build(dir, ["src/Lib"]);

        Assert.Empty(table.Failures);
        Assert.Equal(["AfterTheTraps", "SecondBlock"], table.Components["Tricky"].Parameters.Select(p => p.Property.Name));
    }

    [Fact]
    public void The_brace_scanner_is_linear_on_hostile_input()
    {
        var text = string.Concat(Enumerable.Repeat("$\"{\"{\"}\"}\" /* { */ '{' ", 100_000));
        var sw = Stopwatch.StartNew();
        BraceScanner.MaxDepth(text, 256);
        BraceScanner.FindClose(text, 0, 256);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms for {text.Length} chars");
    }

    // security review R2-1 (forge:02387): generic type arguments nested 70,000 deep overflowed Roslyn's parser and ended the
    // process at 7d7e682, because the guard counted only ( [ {. On that revision these cases end the test host.
    public static TheoryData<int> GenericDepths() => new() { 70_000, 100_000, DeepestGenericUnderTheCap() };

    [Theory]
    [MemberData(nameof(GenericDepths))]
    public async Task Generic_nesting_of_any_depth_the_size_cap_allows_fails_only_its_own_file(int depth)
    {
        var text = DeepGeneric(depth);
        Assert.True(text.Length <= ParseLimits.Default.MaxFileChars);
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Good.cs", Good), ("src/Lib/DeepGeneric.cs", text), ("LICENSE", TestRepo.MitText));

        var table = await TestRepo.BuildOnParseThread(dir, ["src/Lib"]);

        Assert.Equal([new FileFailure("src/Lib/DeepGeneric.cs", "nested too deeply")], table.Failures);
        Assert.Equal(TableState.Partial, table.State);
        Assert.Equal(["Kept"], table.Components["GoodOne"].Parameters.Select(p => p.Property.Name));
        Assert.False(table.Components.ContainsKey("DeepGeneric"));
    }

    [Fact]
    public async Task Razor_generic_nesting_in_a_code_block_fails_only_its_own_file()
    {
        var razor = "@code { [Parameter] public " + string.Concat(Enumerable.Repeat("List<", 100_000)) + "int" + new string('>', 100_000) + " P { get; set; } }";
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Good.cs", Good), ("src/Lib/DeepGeneric.razor", razor), ("LICENSE", TestRepo.MitText));

        var table = await TestRepo.BuildOnParseThread(dir, ["src/Lib"]);

        Assert.Equal([new FileFailure("src/Lib/DeepGeneric.razor", "nested too deeply")], table.Failures);
        Assert.Equal(["Kept"], table.Components["GoodOne"].Parameters.Select(p => p.Property.Name));
    }

    [Fact]
    public async Task Generic_nesting_at_the_limit_is_read_as_before_and_one_level_more_is_refused()
    {
        // The class brace is one level, so 255 type-argument lists reach the limit of 256 and 256 pass it.
        var dir = TestRepo.Create(("src/Lib/Lib.csproj", TestRepo.Csproj()), ("src/Lib/Good.cs", Good),
            ("src/Lib/AtLimit.cs", DeepGeneric(255).Replace("class DeepGeneric ", "class AtLimit ", StringComparison.Ordinal)),
            ("src/Lib/OverLimit.cs", DeepGeneric(256).Replace("class DeepGeneric ", "class OverLimit ", StringComparison.Ordinal)), ("LICENSE", TestRepo.MitText));

        var table = await TestRepo.BuildOnParseThread(dir, ["src/Lib"]);

        Assert.Equal(["P"], table.Components["AtLimit"].Parameters.Select(p => p.Property.Name));
        Assert.Equal([new FileFailure("src/Lib/OverLimit.cs", "nested too deeply")], table.Failures);
        Assert.Equal(256, BraceScanner.MaxDepth(DeepGeneric(255), 256));
        Assert.Equal(257, BraceScanner.MaxDepth(DeepGeneric(256), 256));
    }

    [Theory]
    // Operators that are never a type-argument list are not counted.
    [InlineData("x = 1 << 2 << 3 << 4; y <<= 1; z = a <= b;", 0)]
    // A comparison counts until its statement or bracket ends.
    [InlineData("if (a < b) { c = d < e; } f(g < h, i < j);", 3)]
    // Generic arguments close with > and >>, and => or >= after them take nothing from an enclosing level.
    [InlineData("List<List<int>> a = b => c >= d;", 2)]
    [InlineData("Dictionary<int, List<(int, Func<int>)>> m;", 4)]
    // Angles inside an interpolation hole are dropped when the hole closes.
    [InlineData("var s = $\"{a < b}\"; t = $\"{(List<int>)x}\";", 2)]
    public void Angle_brackets_count_only_while_they_can_be_type_arguments(string code, int depth)
    {
        Assert.Equal(depth, BraceScanner.MaxDepth(code, 256));
    }

    [Fact]
    public void Comparisons_and_shifts_across_a_large_real_shaped_file_do_not_add_up()
    {
        var sb = new StringBuilder("namespace Lib; [System.Flags] public enum Big {");
        for (var i = 0; i < 1000; i++) sb.Append($" F{i} = 1 << {i % 62},");
        sb.Append(" } public class C { void M() {");
        for (var i = 0; i < 1000; i++) sb.Append($" if (a < {i}) b = c < d; for (var k = 0; k < n; k++) x <<= 1;");
        sb.Append(" } }");

        Assert.Equal(4, BraceScanner.MaxDepth(sb.ToString(), 256));
    }

    private static string DeepGeneric(int n) =>
        "namespace Lib; public class DeepGeneric : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public "
        + string.Concat(Enumerable.Repeat("List<", n)) + "int" + new string('>', n) + " P { get; set; } }";

    private static int DeepestGenericUnderTheCap() => (ParseLimits.Default.MaxFileChars - DeepGeneric(0).Length) / 6;

    private static string DeepParens(int n) =>
        "namespace Lib; public class DeepParens : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int X { get; set; } = "
        + new string('(', n) + "1" + new string(')', n) + "; }";

    private static string DeepTernary(int n)
    {
        var sb = new StringBuilder("namespace Lib; public class DeepTernary : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int X { get; set; } = ");
        for (var i = 0; i < n; i++) sb.Append("a ? 1 : ");
        sb.Append("0; }");
        return sb.ToString();
    }

    // Exactly `chars` characters on one line: a property whose initializer is a long chain of additions.
    private static string SingleLine(int chars)
    {
        const string head = "namespace Lib; public class Big : Microsoft.AspNetCore.Components.ComponentBase { [Parameter] public int X { get; set; } = 1";
        const string tail = "; }";
        var sb = new StringBuilder(chars);
        sb.Append(head);
        while (sb.Length + 4 + tail.Length <= chars) sb.Append(" + 1");
        while (sb.Length + tail.Length < chars) sb.Append(' ');
        sb.Append(tail);
        return sb.ToString();
    }
}
