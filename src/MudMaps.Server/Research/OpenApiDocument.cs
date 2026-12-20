using System.Text.Json.Nodes;

namespace MudMaps.Server.Research;

/// <summary>
/// <c>GET /api/v1/openapi.json</c>: an OpenAPI 3.1 description generated from the public catalog, one operation per
/// public tool and nothing else. Built once at startup.
/// </summary>
public static class OpenApiDocument
{
    /// <param name="publicBase">The configured public base URL (https, no trailing slash), or empty for a relative server.</param>
    public static JsonObject Build(ToolCatalog catalog, string publicBase, string instructions, string version)
    {
        if (catalog.Profile != CatalogProfile.Public) throw new ArgumentException("only the public catalog is described", nameof(catalog));
        var paths = new JsonObject();
        foreach (var tool in catalog.ToolsListResult["tools"]!.AsArray())
        {
            var name = tool!["name"]!.GetValue<string>();
            var responses = new JsonObject
            {
                ["200"] = new JsonObject
                {
                    ["description"] = "The tool's answer. isError is true when the tool itself reports a problem.",
                    ["content"] = Json(new JsonObject { ["$ref"] = "#/components/schemas/ToolAnswer" }),
                },
            };
            foreach (var (status, why) in Errors) responses[status] = new JsonObject { ["description"] = why, ["content"] = Json(new JsonObject { ["$ref"] = "#/components/schemas/Error" }) };
            paths[$"/tools/{name}"] = new JsonObject
            {
                ["post"] = new JsonObject
                {
                    ["operationId"] = name,
                    ["description"] = tool["description"]!.DeepClone(),
                    ["requestBody"] = new JsonObject { ["required"] = true, ["content"] = Json(tool["inputSchema"]!.DeepClone()) },
                    ["responses"] = responses,
                },
            };
        }
        return new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject { ["title"] = "Mud Maps", ["version"] = version, ["description"] = instructions },
            // Relative to this document's URL (…/api/v1/) unless a public base is configured.
            ["servers"] = new JsonArray(new JsonObject { ["url"] = publicBase.Length > 0 ? publicBase + "/api/v1" : "." }),
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["schemas"] = new JsonObject
                {
                    ["ToolAnswer"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("tool", "text", "isError"),
                        ["properties"] = new JsonObject
                        {
                            ["tool"] = new JsonObject { ["type"] = "string" },
                            ["text"] = new JsonObject { ["type"] = "string", ["description"] = "The answer, the same text the MCP endpoint returns." },
                            ["isError"] = new JsonObject { ["type"] = "boolean" },
                        },
                    },
                    ["Error"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("error"),
                        ["properties"] = new JsonObject { ["error"] = new JsonObject { ["type"] = "string" } },
                    },
                },
            },
        };
    }

    private static readonly (string Status, string Why)[] Errors =
    [
        ("400", "The arguments are not valid for this tool."),
        ("404", "No such tool."),
        ("413", "The request body is over the size limit."),
        ("415", "The request body is not application/json."),
        ("429", "Over the per-client limit; see Retry-After."),
        ("502", "The answer could not be produced."),
        ("503", "Busy or starting; see Retry-After."),
        ("504", "The answer took too long."),
    ];

    private static JsonObject Json(JsonNode schema) => new() { ["application/json"] = new JsonObject { ["schema"] = schema } };

    /// <summary>A configured public base: an https URL with no query, fragment or trailing slash; anything else is ignored.</summary>
    public static string NormalizeBase(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return "";
        var s = configured.Trim().TrimEnd('/');
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Query.Length == 0 && u.Fragment.Length == 0
            && u.UserInfo.Length == 0 ? s : "";
    }
}
