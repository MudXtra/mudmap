using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MudMaps.Server.Tests.Components;

/// <summary>
/// A real HTTP server on 127.0.0.1 with a per-test handler. It records every request's path and headers, so a test can
/// assert what actually arrived at the far end (for example: no Authorization header reaches codeload).
/// </summary>
internal sealed class FakeServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public sealed record Seen(string Path, IReadOnlyDictionary<string, string> Headers);

    public ConcurrentQueue<Seen> Requests { get; } = new();

    public Uri Base { get; }

    private FakeServer(WebApplication app, Uri baseUri)
    {
        _app = app;
        Base = baseUri;
    }

    public static async Task<FakeServer> StartAsync(Func<HttpContext, Task> handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeServer? self = null;
        app.Run(async ctx =>
        {
            self!.Requests.Enqueue(new Seen(ctx.Request.Path + ctx.Request.QueryString,
                ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            await handler(ctx);
        });
        await app.StartAsync();
        var url = app.Urls.First();
        self = new FakeServer(app, new Uri(url.TrimEnd('/') + "/"));
        return self;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
