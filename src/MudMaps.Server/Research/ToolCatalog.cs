using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MudMaps.Server.Research;

/// <summary>Which door a catalog serves.</summary>
public enum CatalogProfile
{
    /// <summary><c>POST /api/research</c>, the map pages' door: all ten tools, every option, repository enums. Its bytes
    /// are pinned by a golden test and must not change.</summary>
    Pages,

    /// <summary><c>POST /mcp</c> and <c>/api/v1</c>, the door agents are offered: a smaller tool list, fewer options,
    /// and the repository list given once (in the instructions) instead of in every schema.</summary>
    Public,
}

/// <summary>
/// The tools a research door offers: graphify 0.9.108's graph tools and its PR tools, with
/// graphify's names, descriptions and schemas plus a bound on every argument. The schema is also the validator, so
/// what <c>tools/list</c> advertises is exactly what <c>tools/call</c> accepts. Out-of-range values are rejected,
/// never clamped, so callers learn the limits. The pages profile has all ten tools; the public profile has
/// <see cref="PublicTools"/> with the options in <see cref="PublicDropped"/> left out.
/// </summary>
public sealed class ToolCatalog
{
    /// <summary>The tools offered on the public doors, in catalog order.</summary>
    public static readonly IReadOnlyList<string> PublicTools =
        ["query_graph", "get_node", "get_neighbors", "list_prs", "get_pr_impact", "triage_prs", "list_components", "component_api",
            "find_symbol", "find_derived", "find_bases", "find_usages"];

    /// <summary>The component tools (design 1.1): answered in-process from the component tables, public profile only.</summary>
    public static readonly IReadOnlySet<string> ComponentTools = MudMaps.Server.Components.ComponentTools.Names;

    /// <summary>Options the public profile leaves out, per tool.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> PublicDropped = new Dictionary<string, string[]>
    {
        ["query_graph"] = ["demote_docs"],
        ["get_node"] = ["node_id"],
        ["get_neighbors"] = ["node_id"],
        ["list_prs"] = ["base"],
        ["triage_prs"] = ["base"],
    };

    /// <summary>The repository arguments, checked by exact ordinal membership on the public profile.</summary>
    private static readonly string[] RepoArguments = ["project_path", "repo"];

    public static readonly IReadOnlySet<string> GraphTools = new HashSet<string>
        { "query_graph", "get_node", "get_neighbors", "get_community", "god_nodes", "graph_stats", "shortest_path" };

    public static readonly IReadOnlySet<string> PrTools = new HashSet<string> { "list_prs", "get_pr_impact", "triage_prs" };

    private readonly Dictionary<string, JsonObject> _schemas = [];
    private readonly string[] _repos;

    /// <summary>What the component tools' repo takes: the manifest repositories, the mapped ones without
    /// <c>ComponentManifest.NotLookedUp</c> (security review C-2). The graph and pull-request tools take every mapped
    /// repository.</summary>
    private readonly string[] _componentRepos;

    public ToolCatalog(IEnumerable<string> repoFullNames, CatalogProfile profile = CatalogProfile.Pages)
    {
        Profile = profile;
        _repos = repoFullNames.ToArray();
        _componentRepos = [.. _repos.Where(r => !MudMaps.Server.Components.ComponentManifest.NotLookedUp.Contains(r, StringComparer.Ordinal))];
        var repos = new JsonArray(_repos.Select(r => (JsonNode)JsonValue.Create(r)).ToArray());
        using var stream = typeof(ToolCatalog).Assembly.GetManifestResourceStream("MudMaps.Server.Research.graphify-tools.json")
            ?? throw new InvalidOperationException("graphify-tools.json is not embedded");
        var tools = JsonNode.Parse(stream)!.AsArray();
        if (profile == CatalogProfile.Public)
        {
            var kept = tools.Where(t => PublicTools.Contains(t!["name"]!.GetValue<string>())).Select(t => t!.DeepClone()).ToArray();
            tools = new JsonArray([.. kept, .. ComponentSchemas(), .. LookupSchemas()]);
        }
        foreach (var tool in tools)
        {
            var name = tool!["name"]!.GetValue<string>();
            var props = tool["inputSchema"]!["properties"]!.AsObject();
            if (ComponentTools.Contains(name))
            {
                // Built below with their final public shape.
            }
            else if (profile == CatalogProfile.Public)
            {
                ShapePublic(name, tool["inputSchema"]!.AsObject(), props);
            }
            else if (GraphTools.Contains(name))
            {
                // graphify takes any absolute path here; this front takes only a configured repository and rewrites it.
                props["project_path"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = repos.DeepClone(),
                    ["description"] = "Repository (owner/repo) whose own graph to search. Optional — defaults to the merged graph of all mapped repositories.",
                };
            }
            else
            {
                props["repo"]!["enum"] = repos.DeepClone();
            }
            _schemas[name] = tool["inputSchema"]!.AsObject();
        }
        ToolsListResult = new JsonObject { ["tools"] = tools };
        ToolsListJson = ToolsListResult.ToJsonString();
        Names = tools.Select(t => t!["name"]!.GetValue<string>()).ToArray();
    }

    public CatalogProfile Profile { get; }

    /// <summary>The tool names this catalog offers, in order.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>The configured repositories, in order.</summary>
    public IReadOnlyList<string> Repos => _repos;

    private static void ShapePublic(string name, JsonObject schema, JsonObject props)
    {
        foreach (var dropped in PublicDropped.GetValueOrDefault(name, [])) props.Remove(dropped);
        if (GraphTools.Contains(name))
        {
            // No enum: the list is given once, in the instructions. The validator still requires an exact member.
            props["project_path"] = new JsonObject
            {
                ["type"] = "string",
                ["maxLength"] = 100,
                ["description"] = "Repository (owner/repo) whose own graph to search, from the repositories listed in the MCP server instructions and in the description of /api/v1/openapi.json. Optional — defaults to the merged graph of all mapped repositories.",
            };
        }
        else
        {
            props["repo"] = new JsonObject
            {
                ["type"] = "string",
                ["maxLength"] = 100,
                ["description"] = "Repository (owner/repo), from the repositories listed in the MCP server instructions and in the description of /api/v1/openapi.json.",
            };
        }
        // With node_id gone, the name to look up is required.
        if (name is "get_node" or "get_neighbors") schema["required"] = new JsonArray("label");
    }

    private const string RepoDescription = "Repository (owner/repo), from the repositories listed in the MCP server instructions and in the description of /api/v1/openapi.json.";

    /// <summary>
    /// The two component tools' schemas (design 1.1). Their names are checked in code by
    /// <see cref="MudMaps.Server.Components.ComponentTools.CheckArgument"/>, not by a schema pattern, so no caller text
    /// reaches a regular expression (security review R3-3).
    /// </summary>
    private static JsonNode[] ComponentSchemas() =>
    [
        new JsonObject
        {
            ["name"] = "list_components",
            ["description"] = "List the Blazor components of the repositories the component tools cover. Without repo: one line per such repository with its latest NuGet release, component count, licence and table state. With repo: one line per component with its base class. query filters names (case-insensitive). Answers come from each library's latest stable release on NuGet.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["repo"] = new JsonObject { ["type"] = "string", ["maxLength"] = 100, ["description"] = RepoDescription + " Optional." },
                    ["query"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 64, ["description"] = "Part of a component name, for example picker." },
                },
            },
        },
        new JsonObject
        {
            ["name"] = "component_api",
            ["description"] = "The API of one Blazor component: parameters grouped by the class that declares them, with type, default and flags (EditorRequired, cascading, two-way, obsolete); event callbacks; enum values; public methods. Short by default. member returns one parameter, event or method in full, with its description; descriptions=true adds a one-line description to every member. An unknown name answers with near names. From the library's latest stable release on NuGet.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["component"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 100, ["description"] = "Component name, for example MudDatePicker; a generic one as MudSelect, or with its type parameters in angle brackets after the name." },
                    ["repo"] = new JsonObject { ["type"] = "string", ["maxLength"] = 100, ["description"] = RepoDescription + " Needed only when two repositories have a component with that name." },
                    ["member"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 100, ["description"] = "One parameter, event callback or method name, for example DateFormat." },
                    ["descriptions"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "Add the one-line description to every member." },
                },
                ["required"] = new JsonArray("component"),
            },
        },
    ];

    /// <summary>
    /// The four lookup tools, public profile only, after the component tools. Names are literal; there is no pattern.
    /// The four descriptions together stay short so they do not dominate tools/list.
    /// </summary>
    private static JsonNode[] LookupSchemas() =>
    [
        LookupSchema("find_symbol", "Where one type or member is declared: its file, its line and that line.", false),
        LookupSchema("find_derived", "Types that extend or implement this type directly, with file and line.", true),
        LookupSchema("find_bases", "Base classes of this type in order, each with file and line.", false),
        LookupSchema("find_usages", "Tracked files where this name is a whole word, counted by repository.", true),
    ];

    private static JsonObject LookupSchema(string name, string description, bool all) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = all
                ? new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 200, ["description"] = "Declared name, matched exactly." },
                    ["repo"] = new JsonObject { ["type"] = "string", ["maxLength"] = 100, ["description"] = RepoDescription + " Optional." },
                    ["all"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "Also report the other indexed repositories." },
                }
                : new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 200, ["description"] = "Declared name, matched exactly." },
                    ["repo"] = new JsonObject { ["type"] = "string", ["maxLength"] = 100, ["description"] = RepoDescription + " Optional." },
                },
            ["required"] = new JsonArray("name"),
        },
    };

    /// <summary>The <c>tools/list</c> result, built once.</summary>
    public JsonObject ToolsListResult { get; }

    public string ToolsListJson { get; }

    public bool Has(string name) => _schemas.ContainsKey(name);

    /// <summary>Checks a <c>tools/call</c>'s arguments; returns the reason for <c>-32602</c>, or null when they are valid.</summary>
    public string? Validate(string tool, JsonObject args)
    {
        if (!_schemas.TryGetValue(tool, out var schema)) return $"unknown tool '{Clip(tool)}'";
        var props = schema["properties"]!.AsObject();
        foreach (var (key, value) in args)
        {
            if (!props.TryGetPropertyValue(key, out var prop)) return $"unknown argument '{Clip(key)}' for {tool}";
            if (CheckValue(key, value, prop!.AsObject()) is { } error) return error;
            // Public profile: the schema has no enum, so membership is checked here, exactly and ordinally.
            var component = ComponentTools.Contains(tool);
            var allowed = component ? _componentRepos : _repos;
            if (Profile == CatalogProfile.Public && RepoArguments.Contains(key) && !allowed.Contains(value!.GetValue<string>(), StringComparer.Ordinal))
                return component
                    ? $"{key} '{Clip(value.GetValue<string>())}' is not a repository the component tools cover; use one of: {string.Join(", ", allowed)}"
                    : $"{key} '{Clip(value.GetValue<string>())}' is not a mapped repository; use one of: {string.Join(", ", allowed)}";
            if (Profile == CatalogProfile.Public && value is JsonValue sv && sv.GetValueKind() == JsonValueKind.String
                && MudMaps.Server.Components.ComponentTools.CheckArgument(tool, key, sv.GetValue<string>()) is { } nameError)
                return nameError;
        }
        if (schema["required"] is JsonArray required)
        {
            foreach (var r in required)
            {
                var name = r!.GetValue<string>();
                if (!args.ContainsKey(name)) return $"{name} is required";
            }
        }
        // graphify answers a lookup without a name with an error; asking for one up front saves the upstream call.
        if (Profile == CatalogProfile.Pages && tool is "get_node" or "get_neighbors" && !args.ContainsKey("label") && !args.ContainsKey("node_id"))
            return "label or node_id is required";
        return null;
    }

    private static string? CheckValue(string name, JsonNode? value, JsonObject prop)
    {
        var type = prop["type"]!.GetValue<string>();
        if (value is null) return $"{name} must be a {type}";
        switch (type)
        {
            case "string":
                if (value.GetValueKind() != JsonValueKind.String) return $"{name} must be a string";
                return CheckString(name, value.GetValue<string>(), prop);
            case "integer":
                if (value.GetValueKind() != JsonValueKind.Number || !value.AsValue().TryGetValue<long>(out var i))
                    return $"{name} must be an integer";
                return CheckRange(name, i, prop);
            case "number":
                if (value.GetValueKind() != JsonValueKind.Number) return $"{name} must be a number";
                return CheckRange(name, value.GetValue<double>(), prop);
            case "boolean":
                return value.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? null : $"{name} must be a boolean";
            case "array":
                if (value is not JsonArray items) return $"{name} must be an array";
                var max = prop["maxItems"]?.GetValue<int>();
                if (max is { } m && items.Count > m) return $"{name} may have at most {m} items";
                var itemSchema = prop["items"]!.AsObject();
                foreach (var item in items)
                {
                    if (CheckValue($"{name} item", item, itemSchema) is { } error) return error;
                }
                return null;
            default:
                return $"{name} has an unsupported type";
        }
    }

    private static string? CheckString(string name, string s, JsonObject prop)
    {
        if (s.Any(char.IsControl)) return $"{name} must not contain control characters";
        if (prop["enum"] is JsonArray allowed)
        {
            return allowed.Any(a => a!.GetValue<string>() == s) ? null : $"{name} must be one of: {string.Join(", ", allowed.Select(a => a!.GetValue<string>()))}";
        }
        var min = prop["minLength"]?.GetValue<int>() ?? 0;
        var max = prop["maxLength"]?.GetValue<int>();
        if (s.Length < min || (max is { } m && s.Length > m)) return $"{name} must be {min}-{max} characters";
        if (prop["pattern"]?.GetValue<string>() is { } pattern && !Regex.IsMatch(s, pattern)) return $"{name} must match {pattern}";
        return null;
    }

    private static string? CheckRange(string name, double v, JsonObject prop)
    {
        var min = prop["minimum"]?.GetValue<double>();
        var max = prop["maximum"]?.GetValue<double>();
        if ((min is { } lo && v < lo) || (max is { } hi && v > hi)) return $"{name} must be between {min} and {max}";
        return null;
    }

    private static string Clip(string s)
    {
        var clean = new string(s.Where(c => !char.IsControl(c)).Take(64).ToArray());
        return clean;
    }
}

/// <summary>The two catalogs the gateway serves: the pages' (<c>/api/research</c>) and the public one (<c>/mcp</c>, <c>/api/v1</c>).</summary>
public sealed record ToolCatalogs(ToolCatalog Pages, ToolCatalog Public);
