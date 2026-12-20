namespace MudMaps.Server.Components;

/// <summary>
/// The using directives written at one level: the namespace declaration they are in (<see cref="Level"/>, "" for the
/// file), what they import (a namespace, or a type for <c>using static</c>, as written) and the names they define as aliases
/// (<c>using A = ...;</c> and <c>extern alias A;</c>). The binding rule in <see cref="TableBuilder"/> reads them.
/// </summary>
public sealed record UsingScope(string Level, IReadOnlyList<string> Imports, IReadOnlyList<string> Aliases)
{
    /// <summary>
    /// For each <c>using A = X.Y.Z;</c> whose target is a plain (qualified) type name, the name an answer shows for it:
    /// the target's last identifier (<c>Z</c>). The type's own name, not the file's local alias, is what the compiled
    /// library calls it. A target with generic arguments, an array or a tuple has no entry and is shown as written.
    /// </summary>
    public IReadOnlyDictionary<string, string> AliasTargets { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
