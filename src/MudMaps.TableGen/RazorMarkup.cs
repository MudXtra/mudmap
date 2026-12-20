namespace MudMaps.Server.Components;

/// <summary>
/// Removes Razor markup from the C# of a <c>@code</c> block so it can be parsed as C# alone (codebringer:02354 F4): a
/// template expression <c>@&lt;tag&gt;...&lt;/tag&gt;</c> becomes <c>null</c>, and markup written as a statement
/// (<c>&lt;tag&gt;...&lt;/tag&gt;</c> where a statement starts, or an <c>@:</c> line) becomes blank. Markup cannot
/// declare a member, so removing it loses none. Every removed span keeps its length and line breaks. Markup that does
/// not close returns null: the block is then not read, never read in part.
/// </summary>
public static class RazorMarkup
{
    private static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    // Razor code keywords: after @, the keyword's C# follows.
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "else", "foreach", "for", "while", "switch", "do", "try", "catch", "finally", "lock", "using", "await",
    };

    // Code inside markup inside code recurses; the depth is bounded so hostile nesting fails the block, never the stack.
    [ThreadStatic] private static int _depth;
    [ThreadStatic] private static int _maxDepth;

    /// <summary>
    /// The index of the '}' that closes the Razor <c>@code</c> block whose '{' is at <paramref name="open"/>, scanning
    /// its C# and the markup in it as Razor does; -1 when it does not close or nests deeper than <paramref name="maxDepth"/>.
    /// </summary>
    public static int CodeClose(string text, int open, int maxDepth)
    {
        _depth = 0;
        _maxDepth = maxDepth;
        var end = CodeEnd(text.ToCharArray(), open);
        return end < 0 ? -1 : end - 1;
    }

    public static string? Strip(string code)
    {
        _depth = 0;
        if (_maxDepth == 0) _maxDepth = 256;
        var s = code.ToCharArray();
        var i = 0;
        var last = '{';
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && (s[i + 1] == '/' || s[i + 1] == '*'))
            {
                i = SkipComment(s, i);
                continue;
            }
            if (c is '"' or '\'' || (c is '@' or '$' && i + 1 < s.Length && s[i + 1] is '"' or '$' or '@'))
            {
                var end = SkipLiteral(s, i);
                if (end < 0) return null;
                i = end;
                last = '"';
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '*')
            {
                var close = new string(s, i + 2, s.Length - i - 2).IndexOf("*@", StringComparison.Ordinal);
                if (close < 0) return null;
                Blank(s, i, i + 2 + close + 2);
                i += 2 + close + 2;
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '<')
            {
                var end = Element(s, i + 1);
                if (end < 0) return null;
                Blank(s, i, end);
                s[i] = 'n';
                s[i + 1] = 'u';
                s[i + 2] = 'l';
                s[i + 3] = 'l';
                i = end;
                last = 'l';
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == ':' && last is '{' or '}' or ';')
            {
                var nl = Array.IndexOf(s, '\n', i);
                var end = nl < 0 ? s.Length : nl;
                Blank(s, i, end);
                i = end;
                continue;
            }
            if (c == '@' && last is '{' or '}' or ';' or ':' && i + 1 < s.Length && (char.IsAsciiLetter(s[i + 1]) || s[i + 1] is '_' or '(' or '{'))
            {
                // At a statement: @if, @foreach and the like are their C#; @{ } is a block; @Expr and @(Expr) are output, not C#.
                var word = Word(s, i + 1);
                if (s[i + 1] == '{' || Keywords.Contains(word))
                {
                    s[i] = ' ';
                    i++;
                    continue;
                }
                var end = Implicit(s, i);
                if (end < 0) return null;
                Blank(s, i, end);
                i = end;
                continue;
            }
            if (c == '<' && last is '{' or '}' or ';' or ':' && i + 1 < s.Length && char.IsAsciiLetter(s[i + 1]))
            {
                var end = Element(s, i);
                if (end < 0) return null;
                Blank(s, i, end);
                i = end;
                last = '}';
                continue;
            }
            last = c;
            i++;
        }
        return new string(s);
    }

    private static void Blank(char[] s, int from, int to)
    {
        for (var k = from; k < to; k++)
        {
            if (s[k] is not ('\n' or '\r')) s[k] = ' ';
        }
    }

    private static int SkipComment(char[] s, int i)
    {
        if (s[i + 1] == '/')
        {
            var nl = Array.IndexOf(s, '\n', i);
            return nl < 0 ? s.Length : nl;
        }
        for (var k = i + 2; k + 1 < s.Length; k++)
        {
            if (s[k] == '*' && s[k + 1] == '/') return k + 2;
        }
        return s.Length;
    }

    /// <summary>The end of a string or char literal starting at <paramref name="i"/> (regular, verbatim, interpolated or raw), or -1.</summary>
    private static int SkipLiteral(char[] s, int i)
    {
        var verbatim = false;
        var interpolated = false;
        var k = i;
        while (k < s.Length && s[k] is '@' or '$')
        {
            if (s[k] == '@') verbatim = true;
            else interpolated = true;
            k++;
        }
        if (k >= s.Length) return -1;
        var quote = s[k];
        if (quote == '\'')
        {
            for (var j = k + 1; j < s.Length; j++)
            {
                if (s[j] == '\\') j++;
                else if (s[j] == '\'') return j + 1;
                else if (s[j] == '\n') return -1;
            }
            return -1;
        }
        if (quote != '"') return k;
        // Raw string: three or more quotes.
        var q = 0;
        while (k + q < s.Length && s[k + q] == '"') q++;
        if (q >= 3)
        {
            for (var j = k + q; j + q <= s.Length; j++)
            {
                var all = true;
                for (var m = 0; m < q && all; m++) all = s[j + m] == '"';
                if (all) return j + q;
            }
            return -1;
        }
        var depth = 0;
        for (var j = k + 1; j < s.Length; j++)
        {
            var ch = s[j];
            if (depth > 0)
            {
                if (ch is '"' or '\'' || (ch is '@' or '$' && j + 1 < s.Length && s[j + 1] is '"' or '$' or '@'))
                {
                    var e = SkipLiteral(s, j);
                    if (e < 0) return -1;
                    j = e - 1;
                }
                else if (ch == '{') depth++;
                else if (ch == '}') depth--;
                continue;
            }
            if (interpolated && ch == '{')
            {
                if (j + 1 < s.Length && s[j + 1] == '{') j++;
                else depth = 1;
                continue;
            }
            if (verbatim)
            {
                if (ch == '"')
                {
                    if (j + 1 < s.Length && s[j + 1] == '"') j++;
                    else return j + 1;
                }
                continue;
            }
            if (ch == '\\') j++;
            else if (ch == '"') return j + 1;
            else if (ch == '\n') return -1;
        }
        return -1;
    }

    /// <summary>The end of the element whose start tag is at <paramref name="lt"/>, with balanced tags; -1 when it does not close.</summary>
    private static int Element(char[] s, int lt)
    {
        if (++_depth > _maxDepth) return -1;
        try
        {
            return ElementCore(s, lt);
        }
        finally
        {
            _depth--;
        }
    }

    private static int ElementCore(char[] s, int lt)
    {
        var depth = 0;
        var i = lt;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '@' && i + 1 < s.Length && s[i + 1] is '(' or '{')
            {
                var end = Balanced(s, i + 1);
                if (end < 0) return -1;
                i = end;
                continue;
            }
            if (c == '@' && i + 1 < s.Length && (char.IsAsciiLetter(s[i + 1]) || s[i + 1] == '_'))
            {
                // Code in markup: a keyword with its parenthesised header and its code blocks (else, catch, finally and a
                // do's while follow), or an implicit expression. Its C# may hold '<', so it is scanned as code.
                var word = Word(s, i + 1);
                var end = Implicit(s, i);
                if (end < 0) return -1;
                if (Keywords.Contains(word)) end = Blocks(s, end);
                if (end < 0) return -1;
                i = end;
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '*')
            {
                var close = new string(s, i + 2, s.Length - i - 2).IndexOf("*@", StringComparison.Ordinal);
                if (close < 0) return -1;
                i += 2 + close + 2;
                continue;
            }
            if (c == '<' && i + 3 < s.Length && s[i + 1] == '!' && s[i + 2] == '-' && s[i + 3] == '-')
            {
                var close = new string(s, i, s.Length - i).IndexOf("-->", StringComparison.Ordinal);
                if (close < 0) return -1;
                i += close + 3;
                continue;
            }
            if (c == '<' && i + 1 < s.Length && (char.IsAsciiLetter(s[i + 1]) || s[i + 1] == '/'))
            {
                var closing = s[i + 1] == '/';
                var nameStart = closing ? i + 2 : i + 1;
                var n = nameStart;
                while (n < s.Length && (char.IsAsciiLetterOrDigit(s[n]) || s[n] is '-' or '_' or ':' or '.')) n++;
                var name = new string(s, nameStart, n - nameStart);
                var end = TagEnd(s, n);
                if (end < 0) return -1;
                var selfClosing = s[end - 2] == '/';
                if (closing) depth--;
                else if (!selfClosing && !Void.Contains(name)) depth++;
                i = end;
                if (depth <= 0) return depth == 0 ? i : -1;
                continue;
            }
            i++;
        }
        return -1;
    }

    /// <summary>After a keyword's header: its code block, and the else, catch, finally or while that continue it; -1 when one does not close.</summary>
    private static int Blocks(char[] s, int i)
    {
        while (true)
        {
            var j = i;
            while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
            if (j >= s.Length || s[j] != '{') return i;
            var end = CodeEnd(s, j);
            if (end < 0) return -1;
            i = end;
            var k = i;
            while (k < s.Length && char.IsWhiteSpace(s[k])) k++;
            var next = Word(s, k);
            if (next is not ("else" or "catch" or "finally" or "while")) return i;
            i = k + next.Length;
            var h = i;
            while (h < s.Length && char.IsWhiteSpace(s[h])) h++;
            if (next == "else" && Word(s, h) == "if")
            {
                h += 2;
                while (h < s.Length && char.IsWhiteSpace(s[h])) h++;
            }
            if (h < s.Length && s[h] == '(')
            {
                var close = Balanced(s, h);
                if (close < 0) return -1;
                i = close;
            }
            if (next == "while") return i;
        }
    }

    /// <summary>
    /// The index after the '}' that closes the C# code block at <paramref name="open"/>: literals and comments skipped,
    /// and markup where a statement starts skipped as an element, as in <see cref="Strip"/>; -1 when it does not close.
    /// </summary>
    private static int CodeEnd(char[] s, int open)
    {
        if (++_depth > _maxDepth) return -1;
        try
        {
            return CodeEndCore(s, open);
        }
        finally
        {
            _depth--;
        }
    }

    private static int CodeEndCore(char[] s, int open)
    {
        var depth = 0;
        var last = '{';
        var i = open;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && (s[i + 1] == '/' || s[i + 1] == '*'))
            {
                i = SkipComment(s, i);
                continue;
            }
            if (c is '"' or '\'' || (c is '@' or '$' && i + 1 < s.Length && s[i + 1] is '"' or '$' or '@'))
            {
                var end = SkipLiteral(s, i);
                if (end < 0) return -1;
                i = end;
                last = '"';
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '*')
            {
                var close = new string(s, i + 2, s.Length - i - 2).IndexOf("*@", StringComparison.Ordinal);
                if (close < 0) return -1;
                i += 2 + close + 2;
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '<')
            {
                var end = Element(s, i + 1);
                if (end < 0) return -1;
                i = end;
                last = 'l';
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == ':' && last is '{' or '}' or ';')
            {
                var nl = Array.IndexOf(s, '\n', i);
                i = nl < 0 ? s.Length : nl;
                continue;
            }
            if (c == '@' && last is '{' or '}' or ';' or ':' && i + 1 < s.Length && (char.IsAsciiLetter(s[i + 1]) || s[i + 1] is '_' or '('))
            {
                var word = Word(s, i + 1);
                if (Keywords.Contains(word))
                {
                    i++;
                    continue;
                }
                var end = Implicit(s, i);
                if (end < 0) return -1;
                i = end;
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '{')
            {
                i++;
                continue;
            }
            if (c == '<' && last is '{' or '}' or ';' or ':' && i + 1 < s.Length && char.IsAsciiLetter(s[i + 1]))
            {
                var end = Element(s, i);
                if (end < 0) return -1;
                i = end;
                last = '}';
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i + 1;
            last = c;
            i++;
        }
        return -1;
    }

    private static string Word(char[] s, int i)
    {
        var j = i;
        while (j < s.Length && (char.IsAsciiLetterOrDigit(s[j]) || s[j] == '_')) j++;
        return new string(s, i, j - i);
    }

    /// <summary>
    /// The end of the Razor code at '@' <paramref name="at"/>: a keyword and its parenthesised header (<c>@foreach (...)</c>),
    /// or an implicit expression (<c>@a.b(c)[d]</c>); -1 when a bracket does not close.
    /// </summary>
    private static int Implicit(char[] s, int at)
    {
        var i = at + 1;
        if (i < s.Length && s[i] == '(') return Balanced(s, i);
        var word = Word(s, i);
        i += word.Length;
        if (Keywords.Contains(word))
        {
            var j = i;
            while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
            return j < s.Length && s[j] == '(' ? Balanced(s, j) : i;
        }
        while (i < s.Length)
        {
            if (s[i] is '(' or '[')
            {
                var end = Balanced(s, i);
                if (end < 0) return -1;
                i = end;
            }
            else if (s[i] == '.' && i + 1 < s.Length && (char.IsAsciiLetter(s[i + 1]) || s[i + 1] == '_'))
            {
                i = i + 1 + Word(s, i + 1).Length;
            }
            else if (s[i] == '?' && i + 2 < s.Length && s[i + 1] == '.' && char.IsAsciiLetter(s[i + 2]))
            {
                i = i + 2 + Word(s, i + 2).Length;
            }
            else break;
        }
        return i;
    }

    /// <summary>The index after the '&gt;' that ends a tag, honouring quoted attribute values and @( ) expressions.</summary>
    private static int TagEnd(char[] s, int i)
    {
        while (i < s.Length)
        {
            var c = s[i];
            if (c is '"' or '\'')
            {
                var close = Array.IndexOf(s, c, i + 1);
                if (close < 0) return -1;
                i = close + 1;
                continue;
            }
            if (c == '@' && i + 1 < s.Length && s[i + 1] is '(' or '{')
            {
                var end = Balanced(s, i + 1);
                if (end < 0) return -1;
                i = end;
                continue;
            }
            if (c == '>') return i + 1;
            i++;
        }
        return -1;
    }

    /// <summary>The index after the bracket that closes the one at <paramref name="open"/>, skipping C# literals.</summary>
    private static int Balanced(char[] s, int open)
    {
        var want = s[open] switch { '(' => ')', '[' => ']', _ => '}' };
        var opener = s[open];
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            var c = s[i];
            if (c is '"' or '\'' || (c is '@' or '$' && i + 1 < s.Length && s[i + 1] is '"' or '$'))
            {
                var e = SkipLiteral(s, i);
                if (e < 0) return -1;
                i = e - 1;
                continue;
            }
            // A template passed as an argument is markup, not C#.
            if (c == '@' && i + 1 < s.Length && s[i + 1] == '<')
            {
                var e = Element(s, i + 1);
                if (e < 0) return -1;
                i = e - 1;
                continue;
            }
            if (c == opener) depth++;
            else if (c == want && --depth == 0) return i + 1;
        }
        return -1;
    }
}
