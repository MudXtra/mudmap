using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using MudMaps.Server.Research;

namespace MudMaps.Server.Tests;

/// <summary>
/// The three doors together: /mcp and /api/v1 (public catalog, one call path) and /api/research (pages catalog).
/// security review R1-1, R1-3 to R1-7, R1-9 to R1-11, against the running app with the fake graphify child.
/// </summary>
public class PublicDoorTests
{
    private static Task<(HttpStatusCode Status, JsonObject? Body, HttpResponseMessage Response)> Post(HttpClient c, string path, string json,
        string? contentType = "application/json", Action<HttpRequestMessage>? edit = null)
    {
        if (contentType is not null) return GatewayTests.Post(c, path, json, contentType, edit);
        return PostNoType(c, path, json);
    }

    private static async Task<(HttpStatusCode, JsonObject?, HttpResponseMessage)> PostNoType(HttpClient c, string path, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json)) };
        request.Content.Headers.ContentType = null;
        var response = await c.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length > 0 ? JsonNode.Parse(text) as JsonObject : null, response);
    }

    private static string Mcp(string tool, string args) => GatewayTests.Call(tool, args);

    private static string Rest(string tool, string args) => $$"""{"tool":"{{tool}}","arguments":{{args}}}""";

    private static string McpText(JsonObject body) => body["result"]!["content"]![0]!["text"]!.GetValue<string>();

    /// <summary>One valid call on each door in turn, by index; 3 and 4 are the component tools on /mcp and /api/v1 (R3-4).</summary>
    private static Task<(HttpStatusCode Status, JsonObject? Body, HttpResponseMessage Response)> ValidCall(HttpClient c, int i) => (i % 5) switch
    {
        0 => Post(c, "/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}"""),
        1 => Post(c, "/api/v1/tools/list_prs", "{}"),
        2 => Post(c, "/api/research", Rest("list_prs", "{}")),
        3 => Post(c, "/mcp", Mcp("component_api", """{"component":"MudDatePicker"}""")),
        _ => Post(c, "/api/v1/tools/list_components", "{}"),
    };

    /// <summary>the repository list swap  through the real doors: the component tools take MyNihongo/MudBlazor.Markdown as
    /// before; every tool refuses MudXtra/MudXtra.CodeAnalysis, which left the list.</summary>
    [Fact]
    public async Task The_public_doors_take_markdown_and_refuse_the_repository_that_left_the_list()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var c = h.Client("203.0.113.46");
        const string Md = "MyNihongo/MudBlazor.Markdown";
        foreach (var (tool, args) in new[] { ("list_components", $$"""{"repo":"{{Md}}"}"""), ("component_api", $$"""{"component":"MudMarkdown","repo":"{{Md}}"}""") })
        {
            var (v1, body, _) = await Post(c, "/api/v1/tools/" + tool, args);
            Assert.Equal(HttpStatusCode.OK, v1);
            Assert.DoesNotContain("is not a mapped repository", body!.ToJsonString(), StringComparison.Ordinal);
            var (_, mcp, _) = await Post(c, "/mcp", Mcp(tool, args));
            Assert.Null(mcp!["error"]);
        }
        const string Gone = "MudXtra/MudXtra.CodeAnalysis";
        foreach (var (tool, args) in new[] { ("query_graph", $$"""{"question":"x","project_path":"{{Gone}}"}"""), ("list_prs", $$"""{"repo":"{{Gone}}"}""") })
        {
            var (v1, body, _) = await Post(c, "/api/v1/tools/" + tool, args);
            Assert.Equal(HttpStatusCode.BadRequest, v1);
            Assert.Contains("is not a mapped repository", body!.ToJsonString(), StringComparison.Ordinal);
        }
        foreach (var (tool, args) in new[] { ("list_components", $$"""{"repo":"{{Gone}}"}"""), ("component_api", $$"""{"component":"MudButton","repo":"{{Gone}}"}""") })
        {
            var (v1, body, _) = await Post(c, "/api/v1/tools/" + tool, args);
            Assert.Equal(HttpStatusCode.BadRequest, v1);
            Assert.Contains("is not a repository the component tools cover", body!.ToJsonString(), StringComparison.Ordinal);
        }
    }

    /// <summary>security review C-2 through the real doors: the component tools refuse a mapped repository that has no component
    /// tables, and a wrong spelling, with the security review's text and the 13 repositories; the graph and pull-request tools keep the
    /// mapped list and their text.</summary>
    [Fact]
    public async Task The_public_doors_refuse_a_repository_without_component_tables_for_the_component_tools_only()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var c = h.Client("203.0.113.47");
        var all = string.Join(", ", PublicProfileTests.ComponentRepos);
        foreach (var repo in new[] { "MudBlazor/ThemeManager", "mudblazor/thememanager", "mynihongo/mudblazor.markdown" })
        {
            foreach (var (tool, args) in new[] { ("list_components", $$"""{"repo":"{{repo}}"}"""), ("component_api", $$"""{"component":"MudThemeManager","repo":"{{repo}}"}""") })
            {
                var expected = $"repo '{repo}' is not a repository the component tools cover; use one of: {all}";
                var (v1, body, _) = await Post(c, "/api/v1/tools/" + tool, args);
                Assert.Equal(HttpStatusCode.BadRequest, v1);
                Assert.Equal(expected, body!["error"]!.GetValue<string>());
                var (_, mcp, _) = await Post(c, "/mcp", Mcp(tool, args));
                Assert.Equal(-32602, mcp!["error"]!["code"]!.GetValue<int>());
                Assert.Equal(expected, mcp["error"]!["message"]!.GetValue<string>());
                Assert.DoesNotContain("MudBlazor/ThemeManager,", expected[expected.IndexOf("use one of", StringComparison.Ordinal)..], StringComparison.Ordinal);
                Assert.DoesNotContain("MudXtra/MudXThemeCreator", expected, StringComparison.Ordinal);
                Assert.Contains("MyNihongo/MudBlazor.Markdown", expected, StringComparison.Ordinal);
            }
        }
        // The graph and pull-request tools take ThemeManager, and refuse a wrong spelling with their own text.
        var (ok, okBody, _) = await Post(c, "/api/v1/tools/list_prs", """{"repo":"MudBlazor/ThemeManager"}""");
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.DoesNotContain("is not a", okBody!.ToJsonString(), StringComparison.Ordinal);
        var (bad, badBody, _) = await Post(c, "/api/v1/tools/query_graph", """{"question":"x","project_path":"mudblazor/thememanager"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.StartsWith("project_path 'mudblazor/thememanager' is not a mapped repository; use one of: ", badBody!["error"]!.GetValue<string>(), StringComparison.Ordinal);
        var (_, mcpBad, _) = await Post(c, "/mcp", Mcp("list_prs", """{"repo":"mudblazor/thememanager"}"""));
        Assert.StartsWith("repo 'mudblazor/thememanager' is not a mapped repository; use one of: ", mcpBad!["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    // ---------------- R1-1: the profiles ----------------

    [Theory]
    [InlineData("god_nodes", "{}")]
    [InlineData("graph_stats", "{}")]
    [InlineData("shortest_path", """{"source":"a","target":"b"}""")]
    [InlineData("get_community", """{"community_id":0}""")]
    public async Task Pages_only_tools_are_unknown_on_the_public_doors_and_answered_on_the_pages_door(string tool, string args)
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var (_, mcp, _) = await Post(h.Client("203.0.113.1"), "/mcp", Mcp(tool, args));
        Assert.Equal(-32602, mcp!["error"]!["code"]!.GetValue<int>());
        Assert.Equal($"unknown tool '{tool}'", mcp["error"]!["message"]!.GetValue<string>());
        var (v1Status, v1, _) = await Post(h.Client("203.0.113.2"), $"/api/v1/tools/{tool}", args);
        Assert.Equal(HttpStatusCode.NotFound, v1Status);
        Assert.Equal($"unknown tool '{tool}'", v1!["error"]!.GetValue<string>());
        var before = h.ToolCalls().Count;
        var (pagesStatus, pages, _) = await Post(h.Client("203.0.113.3"), "/api/research", Rest(tool, args));
        Assert.Equal(HttpStatusCode.OK, pagesStatus);
        Assert.StartsWith("Graph: mud (merged)", pages!["text"]!.GetValue<string>());
        Assert.Equal(before + 1, h.ToolCalls().Count);
    }

    [Theory]
    [InlineData("query_graph", """{"question":"x","demote_docs":false}""", "demote_docs")]
    [InlineData("get_node", """{"node_id":"a"}""", "node_id")]
    [InlineData("get_neighbors", """{"node_id":"a"}""", "node_id")]
    [InlineData("list_prs", """{"base":"dev"}""", "base")]
    [InlineData("triage_prs", """{"base":"dev"}""", "base")]
    public async Task Dropped_options_are_refused_on_the_public_doors_and_accepted_on_the_pages_door(string tool, string args, string option)
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var (_, mcp, _) = await Post(h.Client("203.0.113.1"), "/mcp", Mcp(tool, args));
        Assert.Equal($"unknown argument '{option}' for {tool}", mcp!["error"]!["message"]!.GetValue<string>());
        var (v1Status, v1, _) = await Post(h.Client("203.0.113.2"), $"/api/v1/tools/{tool}", args);
        Assert.Equal(HttpStatusCode.BadRequest, v1Status);
        Assert.Equal($"unknown argument '{option}' for {tool}", v1!["error"]!.GetValue<string>());
        var (pagesStatus, pages, _) = await Post(h.Client("203.0.113.3"), "/api/research", Rest(tool, args));
        Assert.Equal(HttpStatusCode.OK, pagesStatus);
        Assert.NotNull(pages!["text"]);
    }

    // ---------------- R1-3: one shared bucket ----------------

    [Fact]
    public async Task Thirty_mixed_calls_across_the_three_doors_then_the_31st_is_429()
    {
        await using var h = new ResearchHarness();
        var c = h.Client("203.0.113.30");
        for (var i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.OK, (await ValidCall(c, i)).Status);
        foreach (var door in new[] { 0, 1, 2, 3, 4 })
        {
            var (status, _, response) = await ValidCall(c, door);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        }
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("203.0.113.31"), 1)).Status);
    }

    [Fact]
    public async Task A_call_held_on_one_door_makes_the_same_client_429_on_the_others()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var slow = Post(h.Client("203.0.113.40"), "/mcp", Mcp("query_graph", """{"question":"sleep:1.5"}"""));
        await ResearchHarness.WaitUntilAsync(() => h.ToolCalls().Any(x => x.ToJsonString().Contains("sleep:1.5")), 5, "slow call never arrived");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(h.Client("203.0.113.40"), "/api/v1/tools/list_prs", "{}")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(h.Client("203.0.113.40"), "/api/research", Rest("list_prs", "{}"))).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(h.Client("203.0.113.40"), "/api/v1/tools/component_api", """{"component":"MudDatePicker"}""")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(h.Client("203.0.113.40"), "/mcp", Mcp("list_components", "{}"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(h.Client("203.0.113.41"), "/api/v1/tools/list_prs", "{}")).Status);
        Assert.Equal(HttpStatusCode.OK, (await slow).Status);
        // And the other way round: held on /api/v1, refused on /mcp.
        var slowV1 = Post(h.Client("203.0.113.42"), "/api/v1/tools/query_graph", """{"question":"sleep:1.6"}""");
        await ResearchHarness.WaitUntilAsync(() => h.ToolCalls().Any(x => x.ToJsonString().Contains("sleep:1.6")), 5, "slow call never arrived");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(h.Client("203.0.113.42"), "/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await slowV1).Status);
    }

    [Fact]
    public async Task The_global_cap_is_one_counter_across_the_three_doors()
    {
        await using var h = new ResearchHarness(new() { ["Maps:Research:GlobalCallsPerMinute"] = "3" });
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("198.51.100.1"), 0)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("198.51.100.2"), 1)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("198.51.100.3"), 2)).Status);
        foreach (var door in new[] { 0, 1, 2, 3, 4 })
        {
            var (status, _, response) = await ValidCall(h.Client($"198.51.100.{10 + door}"), door);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.NotNull(response.Headers.RetryAfter);
        }
    }

    [Fact]
    public async Task Two_ipv6_addresses_in_one_64_share_the_bucket_across_doors()
    {
        await using var h = new ResearchHarness(new() { ["Maps:Research:ClientCallsPerMinute"] = "3" });
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("2001:db8:5:6::1"), 0)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("2001:db8:5:6:ffff::2"), 1)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("2001:db8:5:6:1:2:3:4"), 2)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await ValidCall(h.Client("2001:db8:5:6:abcd::9"), 3)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("2001:db8:5:7::1"), 1)).Status);
    }

    // ---------------- R1-4: refused before counting (F4) ----------------

    public static TheoryData<string, string> Doors() => new()
    {
        { "/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""" },
        { "/api/v1/tools/list_prs", "{}" },
        { "/api/research", """{"tool":"list_prs","arguments":{}}""" },
    };

    [Theory]
    [MemberData(nameof(Doors))]
    public async Task Bad_type_size_method_or_shape_counts_against_nothing(string path, string valid)
    {
        await using var h = new ResearchHarness();
        var c = h.Client("203.0.113.50");
        var big = valid[..^1] + new string(' ', 16 * 1024) + "}";
        for (var round = 0; round < 40; round++)
        {
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await Post(c, path, valid, "text/plain")).Status);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await Post(c, path, valid, contentType: null)).Status);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post(c, path, big)).Status);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await c.PutAsync(path, new StringContent(valid, Encoding.UTF8, "application/json"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, path, "[1,2]")).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, path, "\"text\"")).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, path, "{not json")).Status);
        }
        // 280 refused requests later the client's window is untouched: 30 valid calls on this door all succeed.
        for (var i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.OK, (await Post(c, path, valid)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(c, path, valid)).Status);
    }

    [Fact]
    public async Task Refused_requests_do_not_spend_the_global_window_either()
    {
        await using var h = new ResearchHarness(new() { ["Maps:Research:GlobalCallsPerMinute"] = "2" });
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await Post(h.Client($"192.0.2.{i + 1}"), "/api/research", "{}", "text/plain")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("192.0.2.100"), 0)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ValidCall(h.Client("192.0.2.101"), 2)).Status);
    }

    // ---------------- R1-5: the shape of /api/v1 ----------------

    [Fact]
    public async Task Api_v1_is_404_when_research_is_off_or_its_switch_is_off()
    {
        await using (var off = new ResearchHarness(new() { ["Maps:Research:Enabled"] = "false" }))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await off.Client().GetAsync("/api/v1/tools")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await off.Client().GetAsync("/api/v1/openapi.json")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Post(off.Client(), "/api/v1/tools/list_prs", "{}")).Status);
        }
        await using var switched = new ResearchHarness(new() { ["Maps:Research:PublicHttpEnabled"] = "false" });
        Assert.Equal(HttpStatusCode.NotFound, (await switched.Client().GetAsync("/api/v1/tools")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await switched.Client().GetAsync("/api/v1/openapi.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(switched.Client(), "/api/v1/tools/list_prs", "{}")).Status);
        // The other doors are not affected by that switch.
        Assert.Equal(HttpStatusCode.OK, (await Post(switched.Client(), "/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(switched.Client(), "/api/research", Rest("list_prs", "{}"))).Status);
    }

    [Theory]
    [InlineData("POST", "/api/v1/tools", HttpStatusCode.MethodNotAllowed)]
    [InlineData("POST", "/api/v1/openapi.json", HttpStatusCode.MethodNotAllowed)]
    [InlineData("POST", "/api/v1/tools/list_prs/x", HttpStatusCode.MethodNotAllowed)]
    [InlineData("PUT", "/api/v1/tools/list_prs", HttpStatusCode.MethodNotAllowed)]
    [InlineData("DELETE", "/api/v1/tools", HttpStatusCode.MethodNotAllowed)]
    [InlineData("PATCH", "/api/v1/tools/list_prs", HttpStatusCode.MethodNotAllowed)]
    [InlineData("OPTIONS", "/api/v1/tools", HttpStatusCode.MethodNotAllowed)]
    [InlineData("OPTIONS", "/api/v1/tools/list_prs", HttpStatusCode.MethodNotAllowed)]
    [InlineData("POST", "/api/v1/tools/list%5Fprs", HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/v1/tools/%6Cist_prs", HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/v1/tools/List_prs", HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/v1/tools/LIST_PRS", HttpStatusCode.NotFound)]
    [InlineData("POST", "/API/V1/TOOLS/list_prs", HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/v1/tools/run_shell", HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/v1/tools/list_prs", HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/tools/list_prs", HttpStatusCode.MethodNotAllowed)]
    public async Task Only_post_to_an_exact_tool_name_is_a_call(string method, string path, HttpStatusCode expected)
    {
        await using var h = new ResearchHarness();
        // Over a real socket, written by hand: the in-memory host decodes the path before the app sees it, and
        // System.Uri would turn %5F back into "_" before sending.
        h.UseKestrel();
        h.App.StartServer();
        var port = h.Client().BaseAddress!.Port;
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var stream = tcp.GetStream();
        var body = method is "POST" or "PUT" or "PATCH" ? "{}" : "";
        var head = $"{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n"
            + (body.Length > 0 ? "Content-Type: application/json\r\n" : "") + $"Content-Length: {body.Length}\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var status = (await reader.ReadLineAsync())!.Split(' ')[1];
        Assert.Equal(((int)expected).ToString(System.Globalization.CultureInfo.InvariantCulture), status);
    }

    [Fact]
    public async Task Errors_map_to_the_statuses_mcp_would_give()
    {
        await using var h = new ResearchHarness(new() { ["Maps:Research:UpstreamTimeoutSeconds"] = "1", ["Maps:Research:UnresponsiveRestartSeconds"] = "30" });
        await h.WaitReadyAsync();
        var c = h.Client("203.0.113.60");
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(c, "/api/v1/tools/query_graph", """{"question":"x","depth":9}""")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(c, "/api/v1/tools/god_nodes", "{}")).Status);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post(c, "/api/v1/tools/list_prs", "{" + new string(' ', 17000) + "}")).Status);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await Post(c, "/api/v1/tools/list_prs", "{}", "text/plain")).Status);
        var (bad, badBody, _) = await Post(c, "/api/v1/tools/query_graph", """{"question":"token"}""");
        Assert.Equal(HttpStatusCode.BadGateway, bad);
        Assert.Equal("answer withheld", badBody!["error"]!.GetValue<string>());
        // security review I1: hidden characters go before the scrubber, so a prefix split by a zero-width space is caught.
        var (split, splitBody, _) = await Post(c, "/api/v1/tools/query_graph", """{"question":"splittoken"}""");
        Assert.True(split == HttpStatusCode.BadGateway, $"{(int)split} {splitBody?.ToJsonString()}");
        Assert.Equal("answer withheld", splitBody!["error"]!.GetValue<string>());
        // A tool-level error is a 200 with isError, as MCP gives it.
        var (ok, paths, response) = await Post(c, "/api/v1/tools/query_graph", """{"question":"paths"}""");
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.True(paths!["isError"]!.GetValue<bool>());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var (timeout, _, _) = await Post(c, "/api/v1/tools/query_graph", """{"question":"sleep:2.5"}""");
        Assert.Equal(HttpStatusCode.GatewayTimeout, timeout);
        var (busy, _, busyResponse) = await Post(h.Client("203.0.113.61"), "/api/v1/tools/query_graph", """{"question":"x"}""");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy); // the gate is closed after the timeout
        Assert.NotNull(busyResponse.Headers.RetryAfter);

        await using var limited = new ResearchHarness(new() { ["Maps:Research:ClientCallsPerMinute"] = "1" });
        var lc = limited.Client("203.0.113.62");
        Assert.Equal(HttpStatusCode.OK, (await Post(lc, "/api/v1/tools/list_prs", "{}")).Status);
        var (tooMany, _, tooManyResponse) = await Post(lc, "/api/v1/tools/list_prs", "{}");
        Assert.Equal(HttpStatusCode.TooManyRequests, tooMany);
        Assert.True(tooManyResponse.Headers.RetryAfter?.Delta > TimeSpan.Zero);
    }

    [Fact]
    public async Task An_unavailable_repo_is_400_on_v1_with_mcps_message()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        Directory.Delete(Path.Combine(h.ReposRoot, "MudXtra/MudX", "graphify-out"), recursive: true);
        var (_, mcp, _) = await Post(h.Client("203.0.113.63"), "/mcp", Mcp("get_node", """{"label":"a","project_path":"MudXtra/MudX"}"""));
        var (status, v1, _) = await Post(h.Client("203.0.113.64"), "/api/v1/tools/get_node", """{"label":"a","project_path":"MudXtra/MudX"}""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(mcp!["error"]!["message"]!.GetValue<string>(), v1!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Child_not_ready_is_503_with_retry_after_on_v1()
    {
        await using var h = new ResearchHarness(childArgs: ["--hang-initialize"]);
        _ = h.Host;
        await ResearchHarness.WaitUntilAsync(() => h.Events("start").Count == 1, 10, "child never started");
        var (status, body, response) = await Post(h.Client(), "/api/v1/tools/get_node", """{"label":"a"}""");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal("research is starting, try again shortly", body!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Gets_are_precomputed_bytes_with_an_etag_and_their_own_limit()
    {
        await using var h = new ResearchHarness(new() { ["Maps:Research:V1ReadsPerMinute"] = "3" });
        var c = h.Client("203.0.113.70");
        var response = await c.GetAsync("/api/v1/tools");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var catalog = new ToolCatalog(ResearchHarness.Repos, CatalogProfile.Public);
        Assert.Equal(catalog.ToolsListJson, await response.Content.ReadAsStringAsync());
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        var etag = response.Headers.ETag!;
        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/api/v1/tools");
        conditional.Headers.IfNoneMatch.Add(etag);
        Assert.Equal(HttpStatusCode.NotModified, (await c.SendAsync(conditional)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/openapi.json")).StatusCode);
        var limited = await c.GetAsync("/api/v1/tools");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        // A separate window from the calls: the same client can still call a tool.
        Assert.Equal(HttpStatusCode.OK, (await Post(c, "/api/v1/tools/list_prs", "{}")).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.Client("203.0.113.71").GetAsync("/api/v1/tools")).StatusCode);
    }

    [Fact]
    public async Task Served_openapi_and_tools_pass_the_g8_grep()
    {
        await using var h = new ResearchHarness(new() { ["Maps:Research:PublicBaseUrl"] = "https://example.org/mudmap" });
        foreach (var path in new[] { "/api/v1/tools", "/api/v1/openapi.json" })
        {
            var text = await h.Client().GetStringAsync(path);
            Assert.DoesNotMatch("/home/|/mnt/|/root/|InternalRepos", text);
            Assert.DoesNotContain(h.Dir, text);
        }
        var doc = JsonNode.Parse(await h.Client().GetStringAsync("/api/v1/openapi.json"))!;
        Assert.Equal("https://example.org/mudmap/api/v1", doc["servers"]![0]!["url"]!.GetValue<string>());
    }

    // ---------------- R1-6: no CORS ----------------

    [Fact]
    public async Task No_cors_headers_anywhere_and_security_headers_on_api_v1()
    {
        await using var h = new ResearchHarness();
        var c = h.Client("203.0.113.80");
        var responses = new List<HttpResponseMessage>();
        foreach (var (method, path) in new[] { ("GET", "/api/v1/tools"), ("GET", "/api/v1/openapi.json"), ("OPTIONS", "/api/v1/tools"),
                     ("OPTIONS", "/api/v1/tools/list_prs"), ("POST", "/api/v1/tools/list_prs"), ("OPTIONS", "/mcp"), ("POST", "/mcp"), ("POST", "/api/research") })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Add("Origin", "https://evil.example");
            request.Headers.Add("Access-Control-Request-Method", "POST");
            request.Headers.Add("Access-Control-Request-Headers", "content-type");
            if (method == "POST")
                request.Content = new StringContent(path == "/mcp" ? """{"jsonrpc":"2.0","id":1,"method":"ping"}""" : path == "/api/research" ? Rest("list_prs", "{}") : "{}",
                    Encoding.UTF8, "application/json");
            responses.Add(await c.SendAsync(request));
        }
        Assert.Equal(HttpStatusCode.MethodNotAllowed, responses[2].StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, responses[3].StatusCode);
        foreach (var r in responses)
        {
            var names = r.Headers.Select(x => x.Key).Concat(r.Content.Headers.Select(x => x.Key));
            Assert.DoesNotContain(names, n => n.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        }
        foreach (var r in responses.Take(5))
        {
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Contains("default-src 'self'", r.Headers.GetValues("Content-Security-Policy").Single());
        }
        Assert.Equal("no-store", responses[4].Headers.CacheControl!.ToString());
    }

    // ---------------- R1-7: the same text on /mcp and /api/v1 ----------------

    public static TheoryData<string, string> ParityCases() => new()
    {
        { "query_graph", """{"question":"x"}""" },
        { "query_graph", """{"question":"x","mode":"dfs","depth":2,"token_budget":500,"context_filter":["call"],"project_path":"MudXtra/MudX"}""" },
        { "query_graph", """{"question":"paths"}""" },                       // isError answer
        { "query_graph", """{"question":"errpath"}""" },                     // graphify JSON-RPC error
        { "query_graph", """{"question":"trunc:59139"}""" },                 // rewritten advice
        { "query_graph", """{"question":"x","depth":9}""" },                 // validation error
        { "query_graph", """{"question":"x","project_path":"mudxtra/mudx"}""" },
        { "query_graph", """{"question":"x","demote_docs":true}""" },
        { "get_node", """{"label":"Foo"}""" },
        { "get_node", """{"label":"amb:one","project_path":"MudXtra/MudX"}""" }, // resolved ambiguity
        { "get_node", """{"label":"amb:two"}""" },                           // real ambiguity
        { "get_node", """{}""" },
        { "get_neighbors", """{"label":"Foo","relation_filter":"calls","token_budget":300}""" },
        { "get_neighbors", """{"node_id":"x"}""" },
        { "list_prs", "{}" },
        { "list_prs", """{"repo":"MudBlazor/MudBlazor"}""" },
        { "list_prs", """{"repo":"MudBlazor/MudBlazor/"}""" },
        { "get_pr_impact", """{"pr_number":5,"repo":"MudXtra/MudX"}""" },
        { "get_pr_impact", """{"pr_number":0,"repo":"MudXtra/MudX"}""" },
        { "triage_prs", """{"repo":"MudXtra/MudX"}""" },
        { "triage_prs", """{"base":"dev"}""" },
        { "god_nodes", "{}" },
    };

    [Theory]
    [MemberData(nameof(ParityCases))]
    public async Task Every_public_tool_gives_the_same_text_over_mcp_and_v1(string tool, string args)
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var (ms, mcp, _) = await Post(h.Client("203.0.113.90"), "/mcp", Mcp(tool, args));
        var (vs, v1, _) = await Post(h.Client("203.0.113.91"), $"/api/v1/tools/{tool}", args);
        // cross-review finding 9: status and envelope are checked before anything is dereferenced, and a failure
        // keeps both responses, so a transient upstream error shows as itself.
        var shown = $"mcp {(int)ms} {mcp?.ToJsonString()}\nv1 {(int)vs} {v1?.ToJsonString()}";
        Assert.True(mcp is not null && v1 is not null, shown);
        if (mcp!["result"] is JsonObject result)
        {
            Assert.True(ms == HttpStatusCode.OK && vs == HttpStatusCode.OK, shown);
            var mcpText = result["content"]?[0]?["text"]?.GetValue<string>();
            Assert.True(mcpText is not null && result["isError"] is JsonValue, shown);
            Assert.True(v1!["text"] is JsonValue && v1["isError"] is JsonValue && v1["tool"] is JsonValue, shown);
            Assert.Equal(mcpText, v1["text"]!.GetValue<string>());
            Assert.Equal(result["isError"]!.GetValue<bool>(), v1["isError"]!.GetValue<bool>());
            Assert.Equal(tool, v1["tool"]!.GetValue<string>());
        }
        else
        {
            Assert.True(mcp["error"]?["message"] is JsonValue, shown);
            Assert.True(vs != HttpStatusCode.OK && v1!["error"] is JsonValue, shown);
            Assert.Equal(mcp["error"]!["message"]!.GetValue<string>(), v1!["error"]!.GetValue<string>());
        }
    }

    // ---------------- R1-9: the log line ----------------

    [Fact]
    public async Task One_log_line_per_call_with_no_argument_values()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        const string secret = "zq7SecretQuestionText";
        Assert.Equal(HttpStatusCode.OK, (await Post(h.Client("203.0.113.95"), "/mcp", Mcp("query_graph", $$"""{"question":"{{secret}}-a"}"""))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(h.Client("203.0.113.95"), "/api/v1/tools/get_node", $$"""{"label":"{{secret}}-b","project_path":"MudXtra/MudX"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(h.Client("203.0.113.95"), "/api/research", Rest("get_neighbors", $$"""{"label":"{{secret}}-c"}"""))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(h.Client("203.0.113.95"), "/api/v1/tools/get_node", """{"label":"amb:one"}""")).Status);
        var lines = h.Logs.Entries.Where(e => e.Message.StartsWith("research ", StringComparison.Ordinal)).Select(e => e.Message).ToList();
        Assert.Equal(4, lines.Count);
        Assert.All(lines, l => Assert.Matches(@"^research (query_graph|get_node|get_neighbors) 200 upstream 200 in \d+ ms client [0-9a-f]{8}$", l));
        Assert.DoesNotContain(h.Logs.Entries, e => e.Message.Contains(secret) || e.Message.Contains("MudXtra/MudX") || e.Message.Contains("amb:one")
            || e.Message.Contains("203.0.113.95"));
    }

    // ---------------- R1-10: the ambiguity retry ----------------

    [Fact]
    public async Task One_placeholder_and_one_real_candidate_gives_exactly_one_retry_built_here()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var before = h.ToolCalls().Count;
        var (status, body, _) = await Post(h.Client("203.0.113.100"), "/api/v1/tools/get_node", """{"label":"amb:one","project_path":"MudXtra/MudX"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var text = body!["text"]!.GetValue<string>();
        Assert.StartsWith("Resolved amb:one to src/Real.cs (1 empty placeholder ignored).\nNode: Real", text);
        var calls = h.ToolCalls().Skip(before).ToList();
        Assert.Equal(2, calls.Count);
        // The retry: graphify's own id, the rewritten project path, and no caller text.
        Assert.Equal($$"""{"node_id":"amb_retry_ok","project_path":"{{Path.Combine(h.ReposRoot, "MudXtra/MudX")}}"}""",
            calls[1]["params"]!["arguments"]!.ToJsonString());
        // get_neighbors carries the integer token_budget and nothing else.
        var (_, nb, _) = await Post(h.Client("203.0.113.101"), "/mcp", Mcp("get_neighbors", """{"label":"amb:merged","token_budget":300}"""));
        Assert.StartsWith("Resolved amb:merged to MudBlazor/src/Real.cs (1 empty placeholder ignored).", McpText(nb!));
        Assert.Equal("""{"node_id":"MudBlazor::amb_retry_ok","token_budget":300}""", h.ToolCalls().Last()["params"]!["arguments"]!.ToJsonString());
    }

    [Theory]
    [InlineData("amb:twice", 2)]    // the retry is itself ambiguous: no second retry, the first answer passes through
    [InlineData("amb:malformed", 1)] // not graphify's exact format
    [InlineData("amb:badid", 1)]     // the candidate id fails the node-id rule
    [InlineData("amb:two", 1)]       // two real candidates: real ambiguity
    public async Task Anything_else_passes_through_unchanged(string label, int upstreamCalls)
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var before = h.ToolCalls().Count;
        var (_, pages, _) = await Post(h.Client("203.0.113.102"), "/api/research", Rest("get_node", $$"""{"label":"{{label}}"}"""));
        var (_, v1, _) = await Post(h.Client("203.0.113.103"), "/api/v1/tools/get_node", $$"""{"label":"{{label}}"}""");
        Assert.Equal(pages!["text"]!.GetValue<string>(), v1!["text"]!.GetValue<string>());
        Assert.StartsWith("Ambiguous:", v1["text"]!.GetValue<string>());
        Assert.Equal(1 + upstreamCalls, h.ToolCalls().Count - before);
    }

    [Fact]
    public async Task The_pages_door_and_relation_filter_calls_never_retry()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var before = h.ToolCalls().Count;
        var (_, pages, _) = await Post(h.Client("203.0.113.104"), "/api/research", Rest("get_node", """{"label":"amb:one"}"""));
        Assert.StartsWith("Ambiguous: 'amb:one'", pages!["text"]!.GetValue<string>());
        var (_, filtered, _) = await Post(h.Client("203.0.113.105"), "/api/v1/tools/get_neighbors", """{"label":"amb:one","relation_filter":"calls"}""");
        Assert.StartsWith("Ambiguous: 'amb:one'", filtered!["text"]!.GetValue<string>());
        var (_, query, _) = await Post(h.Client("203.0.113.106"), "/api/v1/tools/query_graph", """{"question":"amb:one"}""");
        Assert.StartsWith("Ambiguous: 'amb:one'", query!["text"]!.GetValue<string>());
        Assert.Equal(3, h.ToolCalls().Count - before);
    }

    [Fact]
    public async Task The_retry_gets_only_the_time_left_of_the_overall_deadline()
    {
        // First call 1.2 s of a 2 s deadline; the retry would take 5 s but gets only the 0.8 s left, then the first
        // answer is returned. With a fresh 20 s timeout the call would take about 6 s.
        await using var h = new ResearchHarness(new() { ["Maps:Research:OverallTimeoutSeconds"] = "2", ["Maps:Research:UnresponsiveRestartSeconds"] = "30" });
        await h.WaitReadyAsync();
        var watch = Stopwatch.StartNew();
        var (status, body, _) = await Post(h.Client("203.0.113.107"), "/api/v1/tools/get_node", """{"label":"amb:sleep:1.2"}""");
        watch.Stop();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.StartsWith("Ambiguous: 'amb:sleep:1.2'", body!["text"]!.GetValue<string>());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2.6), $"took {watch.Elapsed.TotalSeconds:0.00} s");
        Assert.Equal(ResearchState.Starting, h.Host.State); // the timed-out retry closed the gate, as any timeout does
    }

    [Fact]
    public async Task No_retry_when_too_little_time_is_left()
    {
        await using var h = new ResearchHarness(new() { ["Maps:Research:OverallTimeoutSeconds"] = "1.5" });
        await h.WaitReadyAsync();
        var before = h.ToolCalls().Count;
        var (_, body, _) = await Post(h.Client("203.0.113.108"), "/api/v1/tools/get_node", """{"label":"amb:sleep:1.2"}""");
        Assert.StartsWith("Ambiguous:", body!["text"]!.GetValue<string>());
        Assert.Equal(1, h.ToolCalls().Count - before);
    }

    [Fact]
    public async Task The_resolved_text_is_scrubbed_after_the_rewrite()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var (_, body, _) = await Post(h.Client("203.0.113.109"), "/api/v1/tools/get_node", """{"label":"amb:scrub"}""");
        var text = body!["text"]!.GetValue<string>();
        Assert.StartsWith("Resolved amb:scrub to src/Real.cs", text);
        Assert.Contains("<path>", text);
        Assert.DoesNotContain("/home/", text);
    }

    // ---------------- R1-11: truncation advice ----------------

    [Fact]
    public async Task Budget_advice_is_rewritten_on_the_public_doors_only()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var (_, over, _) = await Post(h.Client("203.0.113.110"), "/api/v1/tools/get_node", """{"label":"trunc:59139"}""");
        var overText = over!["text"]!.GetValue<string>();
        Assert.Contains("token_budget is at most 8000, too few to get all 9; narrow the question or set project_path", overText);
        Assert.DoesNotContain("59139", overText);
        Assert.DoesNotContain("CLI:", overText);
        var (_, within, _) = await Post(h.Client("203.0.113.111"), "/mcp", Mcp("query_graph", """{"question":"trunc:1484"}"""));
        Assert.Contains("raise the token budget to 1484 to get all 9 (token_budget=1484)", McpText(within!));
        Assert.DoesNotContain("CLI:", McpText(within!));
        var (_, pages, _) = await Post(h.Client("203.0.113.112"), "/api/research", Rest("get_node", """{"label":"trunc:59139"}"""));
        Assert.Contains("raise the token budget to 59139 to get all 9 (CLI: --budget 59139, MCP: token_budget=59139)", pages!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Log_has_no_warning_from_a_normal_public_call()
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        Assert.Equal(HttpStatusCode.OK, (await Post(h.Client("203.0.113.113"), "/api/v1/tools/list_prs", "{}")).Status);
        Assert.DoesNotContain(h.Logs.Entries, e => e.Level >= LogLevel.Warning && e.Category.StartsWith("MudMaps.Server.Research.ResearchGateway", StringComparison.Ordinal));
    }
    // ---------------- security review N13: hidden characters in graph answers ----------------

    /// <summary>The fake's "hidden" answer with every hidden character taken out and the layout kept.</summary>
    internal const string HiddenStripped =
        "NODE Ab [control]\n  tabhere cr\nNODE Cd [format]\nNODE Efg [bidi]\nNODE Hijk [zero-width]\nNODE Lm [tag]\nNODE N o [line-separator]";

    [Theory]
    [InlineData("query_graph", "question")]
    [InlineData("get_node", "label")]
    [InlineData("get_neighbors", "label")]
    public async Task Graph_answers_lose_hidden_characters_on_the_public_doors_and_the_pages_door_is_left_as_it_is(string tool, string arg)
    {
        await using var h = new ResearchHarness();
        await h.WaitReadyAsync();
        var args = $$"""{"{{arg}}":"hidden"}""";
        var (_, v1, _) = await Post(h.Client("203.0.113.121"), $"/api/v1/tools/{tool}", args);
        var (_, mcp, _) = await Post(h.Client("203.0.113.122"), "/mcp", Mcp(tool, args));
        var (_, pages, _) = await Post(h.Client("203.0.113.123"), "/api/research", Rest(tool, args));
        foreach (var text in new[] { v1!["text"]!.GetValue<string>(), McpText(mcp!) })
        {
            Assert.Equal(HiddenStripped, text[(text.IndexOf('\n') + 1)..]);
            Assert.DoesNotContain(MudMaps.AgentText.TextScanner.Scan(text), f => f.Class is "control" or "format" or "bidi" or "zero-width" or "tag");
        }
        // The pages profile keeps graphify's text as it is, as N1 left the pages' PR text (shown to people, not agents).
        var raw = pages!["text"]!.GetValue<string>();
        foreach (var c in new[] { "\u0007", "\t", "\r", "\u00AD", "\u202E", "\u2066", "\u200B", "\uFEFF", "\U000E0041", "\u2028" })
            Assert.Contains(c, raw, StringComparison.Ordinal);
    }
}
