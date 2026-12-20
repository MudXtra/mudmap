namespace MudMaps.Server.Components;

/// <summary>
/// Reads the parts of a <c>.razor</c> file that declare an API (design 1.4): <c>@inherits</c>, <c>@typeparam</c>,
/// <c>@namespace</c>, <c>@attribute</c>, and the bodies of <c>@code { }</c> and <c>@functions { }</c>. Markup is not
/// read: parameters are only ever declared inside code blocks. The block matcher is <see cref="BraceScanner"/>,
/// linear and iterative.
/// </summary>
public static class RazorReader
{
    public sealed record Directives(
        string? Inherits,
        string? Namespace,
        IReadOnlyList<(string Name, string? Constraint)> TypeParams,
        IReadOnlyList<string> Attributes,
        IReadOnlyList<string> CodeBlocks)
    {
        /// <summary>The <c>@using</c> directives, as written after the keyword (<c>MudBlazor</c>, <c>A = B.C</c>, <c>static X</c>).</summary>
        public IReadOnlyList<string> Usings { get; init; } = [];

        /// <summary>The <c>@implements</c> directives, in source order. The component tables do not read this.</summary>
        public IReadOnlyList<string> Implements { get; init; } = [];
    }

    /// <summary>The file's directives and code blocks; null when a code block never closes or nests too deep.</summary>
    public static Directives? Read(string text, int maxDepth)
    {
        string? inherits = null;
        string? ns = null;
        var typeParams = new List<(string, string?)>();
        var attributes = new List<string>();
        var blocks = new List<string>();
        var usings = new List<string>();
        var implements = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var at = text.IndexOf('@', i);
            if (at < 0) break;
            // Razor comment @* ... *@
            if (at + 1 < text.Length && text[at + 1] == '*')
            {
                var close = text.IndexOf("*@", at + 2, StringComparison.Ordinal);
                if (close < 0) break;
                i = close + 2;
                continue;
            }
            // @@ is a literal @.
            if (at + 1 < text.Length && text[at + 1] == '@')
            {
                i = at + 2;
                continue;
            }
            var word = ReadWord(text, at + 1);
            var afterWord = at + 1 + word.Length;
            switch (word)
            {
                case "code" or "functions":
                {
                    var j = SkipSpace(text, afterWord);
                    if (j < text.Length && text[j] == '{')
                    {
                        // Razor-aware: markup in the block (multi-line attributes, templates) is not read as C# (02354 F4).
                        var end = RazorMarkup.CodeClose(text, j, maxDepth);
                        if (end < 0) return null;
                        blocks.Add(text[(j + 1)..end]);
                        i = end + 1;
                        continue;
                    }
                    i = afterWord;
                    continue;
                }
                case "inherits" when AtLineStart(text, at):
                    inherits = RestOfLine(text, afterWord);
                    i = afterWord;
                    continue;
                case "implements" when AtLineStart(text, at):
                    // Lookup keeps every implemented interface. Component tables never read this list.
                    if (RestOfLine(text, afterWord) is { } implemented) implements.Add(implemented);
                    i = afterWord;
                    continue;
                case "namespace" when AtLineStart(text, at):
                    ns = RestOfLine(text, afterWord);
                    i = afterWord;
                    continue;
                case "typeparam" when AtLineStart(text, at):
                {
                    // Razor accepts a trailing semicolon ("@typeparam T;"); it is not part of the name or the constraint.
                    var rest = RestOfLine(text, afterWord)?.TrimEnd(';').TrimEnd();
                    if (rest is { Length: > 0 })
                    {
                        var where = rest.IndexOf(" where ", StringComparison.Ordinal);
                        var name = (where < 0 ? rest : rest[..where]).Trim();
                        var constraint = where < 0 ? null : rest[(where + 7)..].Trim();
                        if (constraint is not null)
                        {
                            // "T : struct" -> "struct"
                            var colon = constraint.IndexOf(':');
                            constraint = colon < 0 ? constraint : constraint[(colon + 1)..].Trim();
                        }
                        typeParams.Add((name, constraint));
                    }
                    i = afterWord;
                    continue;
                }
                case "using" when AtLineStart(text, at):
                {
                    // @using is a directive only when it does not open a block (@using (...) { } is a statement).
                    var rest = RestOfLine(text, afterWord);
                    if (rest is not null && !rest.StartsWith('(')) usings.Add(rest.TrimEnd(';').Trim());
                    i = afterWord;
                    continue;
                }
                case "attribute" when AtLineStart(text, at):
                {
                    var rest = RestOfLine(text, afterWord);
                    if (rest is not null) attributes.Add(rest);
                    i = afterWord;
                    continue;
                }
                default:
                    i = at + 1;
                    continue;
            }
        }
        return new Directives(Trim(inherits), Trim(ns), typeParams, attributes, blocks) { Usings = usings, Implements = implements };
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string ReadWord(string s, int i)
    {
        var j = i;
        while (j < s.Length && j - i < 16 && char.IsAsciiLetter(s[j])) j++;
        return s[i..j];
    }

    private static int SkipSpace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    // Directives sit at the start of a line (after indentation).
    private static bool AtLineStart(string s, int at)
    {
        for (var k = at - 1; k >= 0; k--)
        {
            if (s[k] == '\n') return true;
            if (s[k] is not (' ' or '\t' or '\r' or '\uFEFF')) return false;
        }
        return true;
    }

    // The directive's argument: the rest of the line, at most 512 characters.
    private static string? RestOfLine(string s, int i)
    {
        var nl = s.IndexOf('\n', i);
        var end = nl < 0 ? s.Length : nl;
        if (end - i > 512) end = i + 512;
        var rest = s[i..end].Trim();
        return rest.Length == 0 ? null : rest;
    }
}
