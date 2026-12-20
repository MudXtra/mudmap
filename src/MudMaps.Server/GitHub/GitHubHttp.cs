namespace MudMaps.Server.Components;

/// <summary>
/// The primary handler of the server's pinned api.github.com client, the PR reader (moved unchanged from the table library
/// when the generator's GitHub release checks left: the generator holds no api.github.com client).
/// </summary>
public static class GitHubHttp
{
    /// <summary>The handler: redirects off, no cookies, no traceparent copied out.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = System.Diagnostics.DistributedContextPropagator.CreateNoOutputPropagator(),
    };
}
