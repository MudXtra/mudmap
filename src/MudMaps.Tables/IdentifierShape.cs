namespace MudMaps.Server.Components;

/// <summary>
/// The shapes of the names the source readers emit (sentinel:02400 M5, F6), checked by the table writer before it writes
/// and by the reader on every file: a C# identifier (a letter or <c>_</c>, then letters, digits or <c>_</c>), a namespace
/// (empty, or identifiers joined by dots) and a component key (an identifier with an optional generic arity, <c>`1</c>).
/// </summary>
public static class IdentifierShape
{
    /// <summary>The longest name accepted (well beyond any upstream identifier).</summary>
    public const int MaxLength = 512;

    public static bool Name(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > MaxLength || !(char.IsLetter(s[0]) || s[0] == '_')) return false;
        for (var i = 1; i < s.Length; i++)
        {
            if (!(char.IsLetterOrDigit(s[i]) || s[i] == '_')) return false;
        }
        return true;
    }

    public static bool Namespace(string? s) =>
        s is not null && s.Length <= MaxLength && (s.Length == 0 || s.Split('.').All(Name));

    public static bool ComponentKey(string? s)
    {
        if (s is null) return false;
        var tick = s.IndexOf('`');
        if (tick < 0) return Name(s);
        var arity = s[(tick + 1)..];
        return Name(s[..tick]) && arity.Length is > 0 and <= 3 && arity[0] != '0' && arity.All(char.IsAsciiDigit);
    }
}
