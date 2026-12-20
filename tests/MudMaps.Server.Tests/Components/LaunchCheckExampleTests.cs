using System.Text;
using MudMaps.Shared;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// The Connect page's saved HTTP sample is the server's own answer. The launch snapshot is one real
/// <see cref="ComponentTableService"/> cycle, so this posts the saved request through the real HTTP door over the
/// tables the service builds and compares the body byte for byte with the copy compiled into the app. A sample that
/// was edited, or a server whose answer moved, fails here. Set MUDMAPS_EXAMPLE_WRITE=1 to capture the answer into
/// <c>src/MudMaps.Shared/examples/http-response.json</c>, rebuild, then run it again to compare.
/// </summary>
public sealed partial class LaunchCheckTests
{
    [LaunchFact]
    public async Task The_saved_http_example_is_the_servers_answer_to_its_request()
    {
        await using var rig = ComponentDoorTests.Start();
        rig.Snapshots.Value = fx.Snapshot;
        using var request = new HttpRequestMessage(HttpMethod.Post, ConnectExamples.HttpPath)
        {
            Content = new StringContent(ConnectExamples.HttpBody, Encoding.UTF8, "application/json"),
        };
        Assert.Equal("POST", ConnectExamples.HttpMethod);
        using var response = await rig.H.Client("203.0.113.240").SendAsync(request);
        var served = await response.Content.ReadAsStringAsync();
        output.WriteLine($"{(int)response.StatusCode} {response.Content.Headers.ContentType}");
        output.WriteLine(served);
        Assert.Equal(200, (int)response.StatusCode);

        if (Environment.GetEnvironmentVariable("MUDMAPS_EXAMPLE_WRITE") == "1")
        {
            var file = Path.Combine(SourceRoot(), "src", "MudMaps.Shared", "examples", "http-response.json");
            await File.WriteAllTextAsync(file, served, new UTF8Encoding(false));
            output.WriteLine("captured into " + file + "; rebuild and run again to compare the compiled copy");
            return;
        }
        Assert.Equal(served, ConnectExamples.HttpResponse);
        Assert.NotNull(ConnectExamples.HttpResponseText);
    }

    private static string SourceRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MudMaps.slnx"))) return d.FullName;
        throw new InvalidOperationException("MudMaps.slnx not found above the test output");
    }
}
