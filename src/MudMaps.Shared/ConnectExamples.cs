using System.Text;
using System.Text.Json;

namespace MudMaps.Shared;

/// <summary>
/// The saved samples the MCP tab's "See an example" popups show (owner decision). They are compiled into the app,
/// so opening a popup sends no request. The HTTP sample is the server's own answer to <see cref="HttpBody"/>, captured
/// by the launch check through the real HTTP door, and the launch check fails when the server's answer and this copy
/// part ways. The agent sample is the committed agent text the server serves byte for byte, embedded a second time
/// here; a test keeps the two equal.
/// </summary>
public static class ConnectExamples
{
    public const string HttpMethod = "POST";

    public const string HttpPath = "/api/v1/tools/component_api";

    /// <summary>The request body, as sent.</summary>
    public static string HttpBody { get; } = Read("http-request.json");

    /// <summary>The response body, as the server sent it.</summary>
    public static string HttpResponse { get; } = Read("http-response.json");

    /// <summary>The <c>text</c> field of <see cref="HttpResponse"/>, the answer an agent reads; null if it has none.</summary>
    public static string? HttpResponseText { get; } = TextOf(HttpResponse);

    /// <summary>The plain text an agent gets from the agent link: the form with every switch on, skill downloads included.</summary>
    public static string Agent { get; } = Read("agent.txt");

    /// <summary>What the agent text's skills part reads instead while skill downloads are off (the server's default until a
    /// skill version is approved); a test keeps it equal to that line of the served text.</summary>
    public const string AgentSkillsPausedLine = "Skill downloads are paused right now.";

    private static string? TextOf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("text", out var t)
                && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Read(string name)
    {
        using var s = typeof(ConnectExamples).Assembly.GetManifestResourceStream("MudMaps.Shared.examples." + name)
            ?? throw new InvalidOperationException($"examples/{name} is not embedded");
        using var r = new StreamReader(s, new UTF8Encoding(false, true));
        return r.ReadToEnd();
    }
}
