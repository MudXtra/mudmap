namespace MudMaps.Server.Components;

/// <summary>
/// A linear, iterative scan of C# text that skips comments, string, character, verbatim, interpolated and raw string
/// literals, and Razor comments, and counts the brackets outside them. It never recurses: interpolation holes are an
/// explicit stack, so hostile nesting costs memory proportional to the input and no stack (sentinel:02314 F2).
/// <para>Two uses: the pre-parse nesting guard (<see cref="MaxDepth"/>) and the Razor <c>@code</c> block matcher
/// (<see cref="FindClose"/>).</para>
/// <para>The guard also counts angle brackets, because Roslyn's type-argument parser recurses once per <c>&lt;</c>
/// (sentinel:02314 R2-1: <c>List&lt;List&lt;...&gt;&gt;</c> 70,000 deep overflowed the parse thread). A lone <c>&lt;</c>
/// opens and a <c>&gt;</c> closes; <c>&lt;&lt;</c>, <c>&lt;=</c> and <c>&lt;&lt;=</c> never open a type-argument list and are
/// not counted. Less-than cannot be told from a generic by its characters, so the open count of each bracket level is
/// cleared at <c>;</c>, which never occurs inside a type-argument list, and dropped when the level closes: a comparison
/// counts only until its statement or bracket ends.</para>
/// </summary>
public static class BraceScanner
{
    private enum Kind
    {
        Code,
        Regular,
        Verbatim,
        Raw,
        Char,
    }

    private struct Frame
    {
        public Kind Kind;
        public bool Interpolated;
        public int Quotes; // raw strings: the number of quotes that close it
        public int Depth; // code frames: bracket depth inside this hole or block
    }

    /// <summary>
    /// The deepest nesting outside literals and comments, counting ( [ { and open angle brackets, stopping early once it
    /// passes <paramref name="stopAbove"/>.
    /// </summary>
    public static int MaxDepth(string text, int stopAbove)
    {
        var max = 0;
        Walk(text, 0, stopAtClose: false, stopAbove, ref max, out _, countAngles: true);
        return max;
    }

    /// <summary>
    /// The index of the <c>}</c> that closes the block whose body starts at <paramref name="bodyStart"/> (just after
    /// its <c>{</c>), or -1 when the block never closes or nests deeper than <paramref name="maxDepth"/>.
    /// </summary>
    public static int FindClose(string text, int bodyStart, int maxDepth)
    {
        var max = 0;
        return Walk(text, bodyStart, stopAtClose: true, maxDepth, ref max, out var tooDeep, countAngles: false) is var end && tooDeep ? -1 : end;
    }

    private static int Walk(string s, int start, bool stopAtClose, int limit, ref int max, out bool tooDeep, bool countAngles)
    {
        tooDeep = false;
        var stack = new Stack<Frame>();
        stack.Push(new Frame { Kind = Kind.Code, Depth = 0 });
        var depth = 0; // total bracket depth across all code frames
        // Open angle brackets per bracket level (and per interpolation hole), innermost on top; their sum is angleTotal.
        var angles = new Stack<int>();
        angles.Push(0);
        var angleTotal = 0;
        var i = start;
        while (i < s.Length)
        {
            var c = s[i];
            var top = stack.Peek();
            switch (top.Kind)
            {
                case Kind.Code:
                    if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
                    {
                        var nl = s.IndexOf('\n', i + 2);
                        i = nl < 0 ? s.Length : nl + 1;
                        continue;
                    }
                    if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
                    {
                        var close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        i = close < 0 ? s.Length : close + 2;
                        continue;
                    }
                    if (c == '@' && i + 1 < s.Length && s[i + 1] == '*')
                    {
                        var close = s.IndexOf("*@", i + 2, StringComparison.Ordinal);
                        i = close < 0 ? s.Length : close + 2;
                        continue;
                    }
                    if (c == '\'')
                    {
                        stack.Push(new Frame { Kind = Kind.Char });
                        i++;
                        continue;
                    }
                    if (c is '$' or '@' or '"')
                    {
                        switch (TryOpenString(s, i, out var frame, out var next))
                        {
                            case Open.Push:
                                stack.Push(frame);
                                i = next;
                                continue;
                            case Open.Consumed:
                                i = next;
                                continue;
                            default:
                                i++;
                                continue;
                        }
                    }
                    if (c is '(' or '[' or '{')
                    {
                        top.Depth++;
                        stack.Pop();
                        stack.Push(top);
                        depth++;
                        angles.Push(0);
                        if (depth + angleTotal > max) max = depth + angleTotal;
                        if (depth + angleTotal > limit)
                        {
                            tooDeep = true;
                            return -1;
                        }
                        i++;
                        continue;
                    }
                    if (countAngles && c == '<')
                    {
                        if (i + 1 < s.Length && s[i + 1] is '<' or '=')
                        {
                            // << <= <<= : an operator, never a type-argument list.
                            i += i + 2 < s.Length && s[i + 1] == '<' && s[i + 2] == '=' ? 3 : 2;
                            continue;
                        }
                        angles.Push(angles.Pop() + 1);
                        angleTotal++;
                        if (depth + angleTotal > max) max = depth + angleTotal;
                        if (depth + angleTotal > limit)
                        {
                            tooDeep = true;
                            return -1;
                        }
                        i++;
                        continue;
                    }
                    if (countAngles && c == '>')
                    {
                        if (angles.Peek() > 0)
                        {
                            angles.Push(angles.Pop() - 1);
                            angleTotal--;
                        }
                        i++;
                        continue;
                    }
                    if (countAngles && c == ';')
                    {
                        angleTotal -= angles.Pop();
                        angles.Push(0);
                        i++;
                        continue;
                    }
                    if (c is ')' or ']' or '}')
                    {
                        if (c == '}' && top.Depth == 0)
                        {
                            if (stack.Count > 1)
                            {
                                // The end of an interpolation hole: back into its string.
                                stack.Pop();
                                angleTotal -= angles.Pop();
                                i++;
                                continue;
                            }
                            if (stopAtClose) return i;
                            i++;
                            continue;
                        }
                        if (top.Depth > 0)
                        {
                            top.Depth--;
                            stack.Pop();
                            stack.Push(top);
                            depth--;
                            angleTotal -= angles.Pop();
                        }
                        i++;
                        continue;
                    }
                    i++;
                    continue;

                case Kind.Char:
                    if (c == '\\') { i += 2; continue; }
                    if (c == '\'' || c == '\n') stack.Pop();
                    i++;
                    continue;

                case Kind.Regular:
                    if (c == '\\') { i += 2; continue; }
                    if (c == '"' || c == '\n') { stack.Pop(); i++; continue; }
                    if (top.Interpolated && c == '{')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '{') { i += 2; continue; }
                        stack.Push(new Frame { Kind = Kind.Code, Depth = 0 });
                        angles.Push(0);
                        i++;
                        continue;
                    }
                    i++;
                    continue;

                case Kind.Verbatim:
                    if (c == '"')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '"') { i += 2; continue; }
                        stack.Pop();
                        i++;
                        continue;
                    }
                    if (top.Interpolated && c == '{')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '{') { i += 2; continue; }
                        stack.Push(new Frame { Kind = Kind.Code, Depth = 0 });
                        angles.Push(0);
                        i++;
                        continue;
                    }
                    i++;
                    continue;

                case Kind.Raw:
                    // Interpolation holes in raw strings are read as text: braces inside a literal never count.
                    if (c == '"')
                    {
                        var run = 0;
                        while (i + run < s.Length && s[i + run] == '"') run++;
                        if (run >= top.Quotes) stack.Pop();
                        i += run;
                        continue;
                    }
                    i++;
                    continue;
            }
        }
        return -1;
    }

    private enum Open
    {
        None,
        Push,
        Consumed,
    }

    // At s[i] one of $ @ ". Works out which literal starts here, if any.
    private static Open TryOpenString(string s, int i, out Frame frame, out int next)
    {
        frame = default;
        next = i;
        var j = i;
        var interpolated = false;
        var verbatim = false;
        while (j < s.Length && (s[j] == '$' || s[j] == '@'))
        {
            if (s[j] == '$') interpolated = true;
            else verbatim = true;
            j++;
            if (j - i > 8) return Open.None;
        }
        if (j >= s.Length || s[j] != '"') return Open.None;
        var quotes = 0;
        while (j + quotes < s.Length && s[j + quotes] == '"' && quotes < 64) quotes++;
        if (quotes >= 3)
        {
            frame = new Frame { Kind = Kind.Raw, Quotes = quotes, Interpolated = interpolated };
            next = j + quotes;
            return Open.Push;
        }
        if (quotes == 2 && !verbatim)
        {
            // "" is an empty string: it opens and closes here.
            next = j + 2;
            return Open.Consumed;
        }
        frame = new Frame { Kind = verbatim ? Kind.Verbatim : Kind.Regular, Interpolated = interpolated };
        next = j + 1;
        return Open.Push;
    }
}
