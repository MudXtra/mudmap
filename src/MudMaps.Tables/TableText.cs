namespace MudMaps.Server.Components;

/// <summary>Pure text helpers the generator and the component tools share.</summary>
public static class TableText
{
    /// <summary>Replaces whole identifiers that name a type parameter with the argument they take.</summary>
    public static string Substitute(string text, IReadOnlyDictionary<string, string> map)
    {
        if (map.Count == 0 || map.All(kv => kv.Key == kv.Value)) return text;
        var sb = new System.Text.StringBuilder(text.Length + 16);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsLetter(c) || c == '_')
            {
                var j = i + 1;
                while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] == '_')) j++;
                var word = text[i..j];
                var afterDot = i > 0 && text[i - 1] == '.';
                sb.Append(!afterDot && map.TryGetValue(word, out var arg) ? arg : word);
                i = j;
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }
}
