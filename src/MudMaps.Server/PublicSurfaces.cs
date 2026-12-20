using System.Security.Cryptography;
using MudMaps.AgentText;
using MudMaps.Shared;
using AgentTextFacts = MudMaps.AgentText.AgentText;

namespace MudMaps.Server;

/// <summary>The <c>/skills</c> kill switch (security review F15). Off: every <c>/skills</c> path answers 404 and the agent
/// text says downloads are paused.</summary>
public sealed class SkillsOptions
{
    public const string Section = "Maps:Skills";

    /// <summary>Off by default: publishing a skill version needs the owner's approval of that exact version (security review D8), so
    /// a deploy that leaves the setting out serves no skill.</summary>
    public bool Enabled { get; set; } = false;
}

/// <summary>Which of the new public surfaces a request is for, decided from the method-free parts of the request only.
/// The rate limiter and the middleware both use this, so a request is limited exactly where it is served.</summary>
public enum PublicSurface
{
    None,
    AgentText,
    Connect,
    Skills,
}

/// <summary>
/// The agent text at <c>/{app}/connect?agent</c>, the direct-open Connect addresses and <c>/skills/*</c>
/// (design 02321 sections 2, 3 and 5; security review R4a-1, R4a-6, R4a-7, R4a-9). Every body is fixed when the server
/// starts: the agent text is a committed golden embedded in the AgentText assembly, the zips are built from the frozen
/// sources and checked against <c>published.json</c>, and the Connect shell is the site's own <c>index.html</c>.
/// Nothing from the request is written into a response.
/// </summary>
public sealed class PublicSurfaces
{
    /// <summary>The agent text's constant headers (design 3).</summary>
    public const string SandboxCsp = "default-src 'none'; sandbox";
    public const string AgentCacheControl = "public, max-age=300";
    public const string VersionedZipCacheControl = "public, max-age=3600, immutable";

    private readonly IReadOnlyDictionary<string, string> _sites;
    private readonly string _pathBase;
    private readonly UsageCounters _usage;
    private readonly bool _skillsOn;
    private readonly Dictionary<string, Served> _skills = new(StringComparer.Ordinal);

    public AgentTextVariant Variant { get; }

    /// <summary>The bytes served as the agent text: the embedded golden array itself.</summary>
    public byte[] AgentBody { get; }

    public string AgentETag { get; }

    public static readonly string CanonicalLink = $"<{AgentTextFacts.PeoplePage}>; rel=\"canonical\"";

    private sealed record Served(byte[] Body, string ContentType, string CacheControl, string Disposition, string CountKey, string ETag);

    public PublicSurfaces(MapsOptions maps, MudMaps.Server.Research.ResearchOptions research, SkillsOptions skills, UsageCounters usage,
        ILogger<PublicSurfaces> log, IReadOnlyList<SkillPackage>? packages = null)
    {
        _sites = maps.Sites;
        _pathBase = maps.PathBase ?? "";
        _usage = usage;
        packages ??= SkillPackages.All;
        // A version whose bytes differ from its record (R4-2) turns /skills off as a whole: every /skills path is a 404,
        // the agent text is the variant that says downloads are paused, and the Connect page reads the missing index as
        // paused. So nothing advertises a package this server refuses to serve (cross-review finding 7, security review I2).
        var mismatched = packages.Where(p => !p.MatchesRecord).ToList();
        foreach (var p in mismatched)
            log.LogError("Skill {Name} {Version} does not match published.json ({Problem}); /skills is off", p.Release.Name, p.Release.Version,
                p.Problem ?? "zip size or sha256");
        _skillsOn = skills.Enabled && mismatched.Count == 0;
        Variant = AgentTextFacts.Select(research.Enabled, research.PublicHttpEnabled, _skillsOn);
        AgentBody = AgentTextFacts.Golden(Variant);
        AgentETag = StrongETag(AgentBody);
        if (!_skillsOn) return;

        // The latest of a name is the last package of it, as SkillIndex.Latest is the last listed version.
        var latest = packages.GroupBy(p => p.Release.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        foreach (var package in packages)
        {
            var r = package.Release;
            var file = $"attachment; filename=\"{r.Name}-{r.Version}.zip\"";
            _skills[$"/skills/{r.Name}/{r.Version}.zip"] = new(package.Zip, "application/zip", VersionedZipCacheControl, file,
                $"{r.Name}@{r.Version}.zip", StrongETag(package.Zip));
            if (ReferenceEquals(latest[r.Name], package))
            {
                _skills[$"/skills/{r.Name}/latest.zip"] = new(package.Zip, "application/zip", AgentCacheControl, file,
                    $"{r.Name}@latest.zip", StrongETag(package.Zip));
                _skills[$"/skills/{r.Name}/SKILL.md"] = new(package.SkillMd, "text/markdown; charset=utf-8", AgentCacheControl, "inline",
                    $"{r.Name}.md", StrongETag(package.SkillMd));
                // F6: each reference is served like SKILL.md, from the bytes the zip holds and that matched the record.
                foreach (var (reference, data) in package.References)
                    _skills[$"/skills/{r.Name}/{reference.Path}"] = new(data, "text/markdown; charset=utf-8", AgentCacheControl, "inline",
                        $"{r.Name}/{reference.Path}", StrongETag(data));
            }
        }
        var index = SkillPackages.IndexJson(packages.Select(p => p.Release));
        _skills["/skills/index.json"] = new(index, "application/json", AgentCacheControl, "inline", "index", StrongETag(index));
    }

    /// <summary>Whether <c>/skills</c> is served: the switch is on and every package matches its record.</summary>
    public bool SkillsServed => _skillsOn;

    /// <summary>The paths <c>/skills</c> serves while it is on.</summary>
    public IReadOnlyCollection<string> SkillPaths => _skills.Keys;

    public static string StrongETag(byte[] bytes) =>
        "\"" + Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant() + "\"";

    // ---------------- Matching ----------------

    /// <summary>
    /// The site key and the Connect remainder of a path such as <c>/space/connect/components/</c>: the key compared
    /// ordinally with the configured sites, and the remainder after <c>/connect</c> (<c>""</c>, <c>"/"</c>,
    /// <c>"/components"</c>, ...). The path is the decoded <c>Request.Path</c>: a percent-encoded form of an allowed
    /// address is the same resource and is answered the same way (security review N4, decided for decoded equivalence);
    /// case is never folded.
    /// </summary>
    public static bool TryConnectPath(string path, IReadOnlyDictionary<string, string> sites, out string site, out string rest)
    {
        site = "";
        rest = "";
        if (path.Length < 2 || path[0] != '/') return false;
        var slash = path.IndexOf('/', 1);
        if (slash < 0) return false;
        var key = path[1..slash];
        if (!sites.Keys.Contains(key, StringComparer.Ordinal)) return false;
        var after = path[slash..];
        if (!after.StartsWith("/connect", StringComparison.Ordinal)) return false;
        var remainder = after["/connect".Length..];
        if (remainder.Length > 0 && remainder[0] != '/') return false; // /space/connectx
        site = sites.Keys.First(k => string.Equals(k, key, StringComparison.Ordinal));
        rest = remainder;
        return true;
    }

    /// <summary>
    /// The agent query test on the raw query string (security review N3): exactly one <c>&amp;</c>-separated segment, whose
    /// name before any <c>=</c> is exactly <c>agent</c>, with no decoding. The value is never read.
    /// </summary>
    public static bool IsAgentQuery(string? rawQuery)
    {
        if (string.IsNullOrEmpty(rawQuery) || rawQuery[0] != '?') return false;
        var body = rawQuery.AsSpan(1);
        if (body.IndexOf('&') >= 0) return false;
        var eq = body.IndexOf('=');
        var name = eq < 0 ? body : body[..eq];
        return name.SequenceEqual("agent");
    }

    public static PublicSurface Classify(HttpRequest request, IReadOnlyDictionary<string, string> sites)
    {
        var path = request.Path.Value ?? "";
        if (path.Equals("/skills", StringComparison.Ordinal) || path.StartsWith("/skills/", StringComparison.Ordinal)) return PublicSurface.Skills;
        if (!TryConnectPath(path, sites, out _, out var rest)) return PublicSurface.None;
        if (rest is "" or "/mcp" && IsAgentQuery(request.QueryString.Value)) return PublicSurface.AgentText;
        return PublicSurface.Connect;
    }

    // ---------------- Serving ----------------

    /// <summary>Answers the request when it is one of these surfaces; false leaves it to the rest of the pipeline.</summary>
    public async Task<bool> TryHandleAsync(HttpContext ctx)
    {
        switch (Classify(ctx.Request, _sites))
        {
            case PublicSurface.AgentText:
                await WriteAsync(ctx, AgentBody, "text/plain; charset=utf-8", AgentCacheControl, "inline", AgentETag, "agent", UsageCounters.AgentTextKey,
                    canonical: true);
                return true;
            case PublicSurface.Skills:
                if (_skillsOn && _skills.TryGetValue(ctx.Request.Path.Value ?? "", out var s))
                {
                    await WriteAsync(ctx, s.Body, s.ContentType, s.CacheControl, s.Disposition, s.ETag, "skills", s.CountKey, canonical: false);
                }
                else
                {
                    SetSandbox(ctx);
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                }
                return true;
            case PublicSurface.Connect:
                return await ConnectAsync(ctx);
            default:
                return false;
        }
    }

    private static void SetSandbox(HttpContext ctx)
    {
        ctx.Response.Headers.ContentSecurityPolicy = SandboxCsp;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
    }

    /// <summary>One fixed body with fixed headers: 304 on a matching ETag, no body on HEAD, no range processing. Counted
    /// only on a GET answered 200 (R4a-7).</summary>
    private async Task WriteAsync(HttpContext ctx, byte[] body, string contentType, string cacheControl, string disposition, string etag,
        string kind, string key, bool canonical)
    {
        var h = ctx.Response.Headers;
        SetSandbox(ctx);
        h.CacheControl = cacheControl;
        h.ETag = etag;
        if (canonical) h.Link = CanonicalLink;
        if (ctx.Request.Headers.IfNoneMatch == etag)
        {
            ctx.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = contentType;
        h.ContentDisposition = disposition;
        ctx.Response.ContentLength = body.Length;
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        _usage.Increment(kind, key);
        await ctx.Response.Body.WriteAsync(body, ctx.RequestAborted);
    }

    /// <summary>
    /// The direct-open fallback (design 2; R4a-6): <c>/{site}/connect</c> and <c>/{site}/connect/{slug}</c> for a present
    /// tab answer the site's <c>index.html</c>; the same with a trailing slash answers 301 to the form without it, with a
    /// <c>Location</c> built from the configured path base, the site key and the slug constant, never the request, and no
    /// query. Anything else under <c>connect</c> is left to the pipeline, which answers 404.
    /// </summary>
    private async Task<bool> ConnectAsync(HttpContext ctx)
    {
        TryConnectPath(ctx.Request.Path.Value ?? "", _sites, out var site, out var rest);
        var trailing = rest.EndsWith('/') && rest.Length > 0;
        var slugPart = trailing ? rest[..^1] : rest;
        string? slug = slugPart.Length == 0 ? "" : slugPart.Length > 1 && slugPart.IndexOf('/', 1) < 0 ? slugPart[1..] : null;
        if (slug is null) return false;
        var tab = slug.Length == 0 ? ConnectTabs.Present[0] : ConnectTabs.Present.FirstOrDefault(t => string.Equals(t.Slug, slug, StringComparison.Ordinal));
        if (tab is null) return false;
        var index = Path.Combine(_sites[site], "index.html");
        if (!File.Exists(index)) return false;
        if (trailing)
        {
            ctx.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            ctx.Response.Headers.Location = _pathBase + "/" + site + "/connect" + (slug.Length == 0 ? "" : "/" + tab.Slug);
            return true;
        }
        var bytes = await File.ReadAllBytesAsync(index, ctx.RequestAborted);
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/html";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.ContentLength = bytes.Length;
        if (HttpMethods.IsHead(ctx.Request.Method)) return true;
        _usage.Increment("views", "connect");
        await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        return true;
    }
}
