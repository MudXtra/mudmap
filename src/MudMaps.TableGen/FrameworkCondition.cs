using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MudMaps.Server.Components;

/// <summary>
/// The framework condition of a member written under <c>#if</c> (sentinel:02362 FC-1 to FC-3). A table reads one framework
/// build, its highest; a member inside an active <c>#if</c> branch exists only in the builds that condition selects. The
/// answer says so with one phrase from a fixed list, built here by the server: no upstream character, symbol name, path or
/// line number ever reaches it.
/// <list type="bullet">
/// <item>Recognised: <c>NET&lt;n&gt;_0_OR_GREATER</c>, <c>NET&lt;n&gt;_0</c> (n from 5 to 20) and
/// <c>NETSTANDARD2_0</c>/<c>2_1</c>, their <c>!</c>, <c>#else</c>/<c>#elif</c>, nesting, and <c>&amp;&amp;</c> of those.</item>
/// <item>A recognised condition that is one of the four shapes gets its phrase; everything else (custom symbols,
/// <c>DEBUG</c>, <c>||</c>, parentheses, <c>NETSTANDARD</c>, a negated exact framework, anything longer) gets
/// <see cref="Other"/>.</item>
/// </list>
/// </summary>
public static partial class FrameworkCondition
{
    /// <summary>The phrase for a condition that is not one of the four shapes (FC-2).</summary>
    public const string Other = "only in some builds (condition not shown)";

    /// <summary>The phrase shapes, for the agent-text list (FC-5).</summary>
    public static readonly IReadOnlyList<string> Shapes =
    [
        "net{n}.0 and later",
        "net{n}.0 only",
        "before net{n}.0",
        "net{n}.0 and later, before net{m}.0",
        Other,
    ];

    private const int MinVersion = 5;
    private const int MaxVersion = 20;
    // A condition longer than this many terms is not one of the shapes (FC-2).
    private const int MaxTerms = 4;

    // ASCII digits only: \d also matches other scripts' digits, which C# allows in a symbol (sentinel:02367, recommended).
    [GeneratedRegex(@"^NET([0-9]{1,2})_0(_OR_GREATER)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NetSymbol();

    /// <summary>One literal of a conjunction: a symbol, possibly negated. Null symbol: not recognisable.</summary>
    internal readonly record struct Literal(string? Symbol, bool Negated);

    /// <summary>A branch condition: a conjunction of literals, or null when it is not a plain conjunction.</summary>
    internal sealed record Conjunction(IReadOnlyList<Literal> Literals);

    /// <summary>The active conditional regions of a tree: the text span each covers and its condition.</summary>
    public sealed class Regions
    {
        private readonly List<(int Start, int End, Conjunction? Condition)> _list = [];

        public static readonly Regions None = new();

        internal void Add(int start, int end, Conjunction? c) => _list.Add((start, end, c));

        /// <summary>The phrase for a member starting at <paramref name="position"/>; null when no <c>#if</c> encloses it.</summary>
        public string? PhraseAt(int position)
        {
            var literals = new List<Literal>();
            var enclosed = false;
            foreach (var (start, end, c) in _list)
            {
                if (position < start || position >= end) continue;
                enclosed = true;
                if (c is null) return Other;
                literals.AddRange(c.Literals);
            }
            return enclosed ? Phrase(literals) : null;
        }
    }

    /// <summary>The most directives a file may have; past it the file is not read (codebringer:02378 K-3).</summary>
    internal const int MaxDirectives = 10_000;

    /// <summary>The active <c>#if</c>/<c>#elif</c>/<c>#else</c> regions of a parsed tree. Directives in inactive text are not
    /// structured and are not read; only the branch the parse took encloses members. A file with more than
    /// <see cref="MaxDirectives"/> directives throws <see cref="SourceParseException"/> and counts as not read: past the limit
    /// a condition would be lost and a member answered as unconditional (codebringer:02378 K-3).</summary>
    public static Regions Read(CSharpSyntaxNode root)
    {
        var regions = new Regions();
        // One frame per open #if: the conditions of the branches before the current one, the current branch's condition,
        // whether it is active, and where its text starts.
        var stack = new Stack<(List<Conjunction?> Before, Conjunction? Current, bool Active, int Start)>();
        var count = 0;
        for (var d = root.GetFirstDirective(); d is not null; d = d.GetNextDirective())
        {
            if (++count > MaxDirectives) throw new SourceParseException();
            switch (d)
            {
                case IfDirectiveTriviaSyntax i:
                    stack.Push(([], Parse(i.Condition), i.BranchTaken, i.FullSpan.End));
                    break;
                case ElifDirectiveTriviaSyntax e when stack.Count > 0:
                {
                    var f = stack.Pop();
                    if (f.Active) regions.Add(f.Start, e.FullSpan.Start, And(f.Before, f.Current));
                    f.Before.Add(f.Current);
                    stack.Push((f.Before, Parse(e.Condition), e.BranchTaken, e.FullSpan.End));
                    break;
                }
                case ElseDirectiveTriviaSyntax el when stack.Count > 0:
                {
                    var f = stack.Pop();
                    if (f.Active) regions.Add(f.Start, el.FullSpan.Start, And(f.Before, f.Current));
                    f.Before.Add(f.Current);
                    stack.Push((f.Before, new Conjunction([]), el.BranchTaken, el.FullSpan.End));
                    break;
                }
                case EndIfDirectiveTriviaSyntax en when stack.Count > 0:
                {
                    var f = stack.Pop();
                    if (f.Active) regions.Add(f.Start, en.FullSpan.Start, And(f.Before, f.Current));
                    break;
                }
            }
        }
        return regions;
    }

    // The condition of a branch: none of the earlier branches, and its own. An earlier branch negates only when it is a
    // single literal; the negation of a conjunction is a disjunction, which is not one of the shapes.
    private static Conjunction? And(List<Conjunction?> before, Conjunction? current)
    {
        if (current is null) return null;
        var all = new List<Literal>();
        foreach (var b in before)
        {
            if (b is null || b.Literals.Count != 1) return null;
            all.Add(b.Literals[0] with { Negated = !b.Literals[0].Negated });
        }
        all.AddRange(current.Literals);
        return new Conjunction(all);
    }

    private static Conjunction? Parse(ExpressionSyntax e)
    {
        var literals = new List<Literal>();
        var work = new Stack<ExpressionSyntax>();
        work.Push(e);
        while (work.Count > 0)
        {
            var x = work.Pop();
            switch (x)
            {
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.LogicalAndExpression):
                    work.Push(b.Right);
                    work.Push(b.Left);
                    break;
                case IdentifierNameSyntax id:
                    literals.Add(new Literal(id.Identifier.ValueText, false));
                    break;
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, Operand: IdentifierNameSyntax nid }:
                    literals.Add(new Literal(nid.Identifier.ValueText, true));
                    break;
                default:
                    // ||, parentheses, true/false, ==, a negated group: not a plain conjunction (FC-2).
                    return null;
            }
            if (literals.Count > MaxTerms) return null;
        }
        return new Conjunction(literals);
    }

    /// <summary>The phrase for a conjunction of literals (FC-1, FC-2); null when it states no condition at all.</summary>
    private static string? Phrase(List<Literal> literals)
    {
        if (literals.Count == 0) return null;
        if (literals.Count > MaxTerms) return Other;
        int? lower = null, upper = null, exact = null;
        foreach (var l in literals)
        {
            if (l.Symbol is null) return Other;
            var m = NetSymbol().Match(l.Symbol);
            // NETSTANDARD2_0/2_1 are recognised but name no net<n> build: a member under them is "some builds".
            if (!m.Success) return Other;
            var n = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (n is < MinVersion or > MaxVersion) return Other;
            var orGreater = m.Groups[2].Success;
            switch (orGreater, l.Negated)
            {
                case (true, false): lower = Math.Max(lower ?? n, n); break;
                case (true, true): upper = Math.Min(upper ?? n, n); break;
                case (false, false):
                    if (exact is not null && exact != n) return Other;
                    exact = n;
                    break;
                default: return Other; // not net<n>.0 exactly: not one of the shapes
            }
        }
        if (exact is { } e)
        {
            return (lower is null || e >= lower) && (upper is null || e < upper) ? $"net{e}.0 only" : Other;
        }
        return (lower, upper) switch
        {
            ({ } lo, null) => $"net{lo}.0 and later",
            (null, { } up) => $"before net{up}.0",
            ({ } lo, { } up) when lo < up => $"net{lo}.0 and later, before net{up}.0",
            _ => Other,
        };
    }
}
