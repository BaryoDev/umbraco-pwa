// Stated explicitly rather than relying on implicit global usings: which ones the Umbraco
// SDK injects differs between majors, and this host is built against 16, 17 and 18.
using System.Reflection;
using Microsoft.AspNetCore.HttpOverrides;
using Umbraco.Extensions;
using Umbraco.Cms.Core.DependencyInjection;
using BaryoDev.Umbraco.Pwa.Services;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// nginx terminates TLS and proxies to this container over plain HTTP, so without this the app
// sees every request as http no matter what the browser did. OpenIddict, which backs the Umbraco
// login, then refuses the whole flow with "This server only accepts HTTPS requests" (ID2083), and
// the backoffice becomes unreachable while the front end looks perfectly healthy.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

    // The container sees nginx as a Docker bridge address rather than loopback, so the defaults
    // reject it. Safe here because nginx sets both headers on every request rather than appending
    // to whatever a client sent. A site exposing this container directly must not clear these.
    //
    // The property was renamed between the two runtimes this host targets: net9.0, which is
    // Umbraco 16, has only KnownNetworks, and net10.0 obsoletes that name in favour of
    // KnownIPNetworks. Neither name compiles on both, so the conditional is unavoidable.
#if NET10_0_OR_GREATER
    options.KnownIPNetworks.Clear();
#else
    options.KnownNetworks.Clear();
#endif
    options.KnownProxies.Clear();
});

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .Build();

WebApplication app = builder.Build();


await app.BootUmbracoAsync();

// First in the pipeline on purpose. Everything after this point, Umbraco's own middleware
// included, reads the scheme and the client address from the request, so the rewrite has to
// happen before any of it runs.
app.UseForwardedHeaders();

// The offline fallback page is served with Vary: Cookie. The install-time precache must still
// store it, because the worker only applies the Vary rule to runtime cache writes.
app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/demo.html", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.Vary = "Cookie";
            return Task.CompletedTask;
        });
    }

    await next();
});

// Which build of the package this site is actually running, so the publish workflow can refuse to
// ship something the playground never ran.
//
// The MVID rather than the version. A version string cannot tell today's 0.2.0 from yesterday's,
// and it is the server half that needs proving: comparing the generated client only shows the
// client is current, and a server-only change leaves that script byte identical.
//
// Demo code, deliberately, not package code. The package gains no endpoint and no public surface
// for a build concern. A GUID identifying a compilation discloses nothing.
app.MapGet("/build-info", () =>
{
    // Written by the Dockerfile from the source it built, using the same script CI runs. The mvid
    // below stays for information: it cannot be compared against a CI build, because this image is
    // built without .git while CI packs with SourceLink metadata, so the same source yields two
    // different assemblies. The source hash is what the publish gate compares.
    var hashFile = Path.Combine(AppContext.BaseDirectory, "source-hash");
    var sourceHash = File.Exists(hashFile) ? File.ReadAllText(hashFile).Trim() : null;

    return Results.Json(new
    {
        sourceHash,
        mvid = typeof(BaryoDev.Umbraco.Pwa.PwaOptions).Assembly.ManifestModule.ModuleVersionId,
        version = typeof(BaryoDev.Umbraco.Pwa.PwaOptions).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
    });
});

app.MapGet("/cache-control-no-store", (HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.Text("no-store response");
});

app.MapGet("/cache-control-private", (HttpResponse response) =>
{
    response.Headers.CacheControl = "private";
    return Results.Text("private response");
});

// Varies on the cookie, so the response is per-visitor and must not be stored.
app.MapGet("/vary-cookie", (HttpResponse response) =>
{
    response.Headers.Vary = "Accept-Encoding, Cookie";
    return Results.Text("vary cookie response");
});

// Returns a new body on every request for the same key, so a test can tell a copy served from the
// cache apart from one refreshed from the network.
var changingAssetHits = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
app.MapGet("/changing-asset", (string k) =>
    Results.Text("version " + changingAssetHits.AddOrUpdate(k, 1, (_, n) => n + 1)));

// Answers like a media range request does: 206 with a Content-Range. Cache Storage refuses to store
// a partial response, so the worker must hand it back without trying to keep it.
app.MapGet("/partial-asset", (HttpResponse response) =>
{
    response.StatusCode = StatusCodes.Status206PartialContent;
    response.Headers.ContentRange = "bytes 0-6/14";
    return Results.Text("partial", statusCode: StatusCodes.Status206PartialContent);
});

// The demo page at the root, not at /demo.html.
//
// Every listing that sends people here (the README, the NuGet page, the Marketplace description)
// points at the bare origin, and this site has no published content, so the root served Umbraco's
// "Welcome to your Umbraco installation" screen. Two consequences, both silent:
//
//   1. Anyone following the Marketplace link saw a stock empty-Umbraco page, not the package.
//   2. PwaOptions.NavigationFallback defaults to "/", so the service worker precached that same
//      page as the offline fallback. The demo of "works offline" was the installer screen.
//
// A literal route rather than a published content node on purpose. The content lives in an
// external Docker volume that is not in this repository, so a demo that depends on it silently
// reverts to the installer screen the first time that volume is recreated.
app.MapGet("/", (IWebHostEnvironment env) =>
    Results.File(Path.Combine(env.WebRootPath, "demo.html"), "text/html; charset=utf-8"));

app.UseUmbraco()
    .WithMiddleware(u =>
    {
        u.UseBackOffice();
        u.UseWebsite();
    })
    .WithEndpoints(u =>
    {
        u.UseBackOfficeEndpoints();
        u.UseWebsiteEndpoints();
    });

app.MapGet("/test-entry", (IWebHostEnvironment env) =>
    Results.File(Path.Combine(env.WebRootPath, "demo.html"), "text/html; charset=utf-8"));

app.MapGet("/api/browser-test", () => Results.Json(new { source = "live-api" }));
app.MapGet("/redirecting-fallback", () => Results.Redirect("/demo.html"));

app.MapGet("/redirecting-cross-origin-fallback", (HttpRequest request) =>
    // localhost versus 127.0.0.1 is intentional: both names reach this listener, but the browser
    // treats the redirect as genuinely cross-origin.
    Results.Redirect($"{request.Scheme}://localhost:{request.Host.Port}/cross-origin-target"));

app.MapGet("/cross-origin-target", (HttpResponse response) =>
{
    // CORS is required so fetch returns a real response instead of rejecting and being swallowed
    // by the worker's .catch(() => {}). No no-store: the test must depend on the origin/type rule.
    response.Headers.AccessControlAllowOrigin = "*";
    return Results.Text("cross-origin target");
});

// The worker as generated for a site mounted under a path base, so a browser test can run it
// without mounting the whole site under a prefix.
app.MapGet("/path-base-sw.js", (IPwaAssetGenerator generator, string? b) =>
    Results.Text(generator.ServiceWorker(b ?? string.Empty), "text/javascript"));

app.MapGet("/redirecting-sw.js", (IPwaAssetGenerator generator) =>
    Results.Text(
        WorkerWithFallback(generator, "/redirecting-fallback"),
        "text/javascript"));

app.MapGet("/redirecting-cross-origin-sw.js", (IPwaAssetGenerator generator) =>
    Results.Text(
        WorkerWithFallback(generator, "/redirecting-cross-origin-fallback"),
        "text/javascript"));

// The offline-use switch is off on this site, as it is by default. These three serve the worker and
// the client script as they would be with TrackOfflineUse on, and a page that loads them, so a
// browser test can run the counting without turning it on for the whole site.
app.MapGet("/counting-sw.js", (IPwaAssetGenerator generator) =>
    Results.Text(Switched(generator.ServiceWorker(), "const COUNT = false;", "const COUNT = true;"), "text/javascript"));

app.MapGet("/counting-client.js", (IPwaAssetGenerator generator) =>
    Results.Text(
        Switched(
            Switched(generator.Client(), "var USE = false;", "var USE = true;"),
            "BASE + \"/sw.js\"",
            "BASE + \"/counting-sw.js\""),
        "text/javascript"));

app.MapGet("/counting-entry", () =>
    Results.Text(
        "<!doctype html><html><head><title>Counting</title></head><body>"
        + "<script src=\"/counting-client.js\" defer></script></body></html>",
        "text/html; charset=utf-8"));

if (app.Configuration.GetValue<bool>("PwaTestSite:OfflineHooks")) OfflineFixtureHooks.Map(app);

await app.RunAsync();

static string Switched(string script, string marker, string replacement)
{
    if (!script.Contains(marker))
    {
        throw new InvalidOperationException(
            $"The generated script no longer contains {marker}. The browser tests that switch "
            + "offline use on would silently run against the ordinary script.");
    }

    return script.Replace(marker, replacement);
}

static string WorkerWithFallback(IPwaAssetGenerator generator, string fallback)
{
    const string marker = "const NAV_FALLBACK = \"/demo.html\";";
    var worker = generator.ServiceWorker();

    if (!worker.Contains(marker))
    {
        throw new InvalidOperationException(
            $"The generated worker no longer contains {marker}. The browser tests that repoint "
            + "the fallback would silently run against the ordinary worker.");
    }

    return worker.Replace(marker, $"const NAV_FALLBACK = \"{fallback}\";");
}

// Top-level statements generate an internal Program class. WebApplicationFactory<Program> needs it
// public, otherwise a public test fixture cannot derive from the factory.
public partial class Program { }
