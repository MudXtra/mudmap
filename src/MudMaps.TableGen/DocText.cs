using System.Text;

namespace MudMaps.Server.Components;

/// <summary>
/// The first sentence of an XML doc <c>&lt;summary&gt;</c> (design 1.2): <c>&lt;see cref="X"/&gt;</c> becomes
/// <c>X</c>, <c>&lt;paramref&gt;</c> and <c>&lt;typeparamref&gt;</c> their names, other markup is removed, entities
/// are decoded, and the result goes through <see cref="UpstreamText.Clean"/>. A linear scan, no regex.
/// </summary>
public static class DocText
{
    public static string? FirstSentence(string xml)
    {
        if (xml.Length > 16 * 1024) xml = xml[..(16 * 1024)];
        var open = xml.IndexOf("<summary>", StringComparison.OrdinalIgnoreCase);
        if (open < 0) return null;
        var start = open + "<summary>".Length;
        var close = xml.IndexOf("</summary>", start, StringComparison.OrdinalIgnoreCase);
        var inner = close < 0 ? xml[start..] : xml[start..close];
        var text = StripMarkup(inner);
        return UpstreamText.Clean(Sentence(text), UpstreamText.DocCap);
    }

    private static string StripMarkup(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '<')
            {
                var end = s.IndexOf('>', i + 1);
                if (end < 0 || end - i > 512)
                {
                    i++;
                    continue;
                }
                var tag = s[(i + 1)..end];
                if (tag.StartsWith("see", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("paramref", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("typeparamref", StringComparison.OrdinalIgnoreCase))
                {
                    var value = Attr(tag, "cref") ?? Attr(tag, "langword") ?? Attr(tag, "name") ?? Attr(tag, "href");
                    if (value is not null)
                    {
                        if (value.Length > 2 && value[1] == ':') value = value[2..];
                        sb.Append(value);
                    }
                }
                else if (tag.StartsWith("para", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("br", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(' ');
                }
                i = end + 1;
                continue;
            }
            if (c == '&')
            {
                var semi = s.IndexOf(';', i + 1);
                if (semi > 0 && semi - i <= 8)
                {
                    var entity = s[(i + 1)..semi];
                    var decoded = entity switch
                    {
                        "lt" => "<",
                        "gt" => ">",
                        "amp" => "&",
                        "quot" => "\"",
                        "apos" => "'",
                        _ => null,
                    };
                    if (decoded is not null)
                    {
                        sb.Append(decoded);
                        i = semi + 1;
                        continue;
                    }
                }
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static string? Attr(string tag, string name)
    {
        var key = name + "=";
        var at = tag.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var q = at + key.Length;
        if (q >= tag.Length || (tag[q] != '"' && tag[q] != '\'')) return null;
        var end = tag.IndexOf(tag[q], q + 1);
        return end < 0 ? null : tag[(q + 1)..end];
    }

    // Up to and including the first ". " (or ".\n") that ends a sentence; the whole text when there is none.
    private static string Sentence(string text)
    {
        var t = text.Trim();
        for (var i = 0; i < t.Length - 1; i++)
        {
            if (t[i] == '.' && char.IsWhiteSpace(t[i + 1]))
            {
                // "e.g. " and "i.e. " do not end a sentence.
                if (i >= 3 && (t[(i - 3)..(i + 1)] is "e.g." or "i.e.")) continue;
                return t[..(i + 1)];
            }
        }
        return t;
    }
}
