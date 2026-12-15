// Stated explicitly rather than relying on implicit global usings: which ones the Umbraco
// SDK injects differs between majors, and this host is built against 16, 17 and 18.
using System.Reflection;
using Microsoft.AspNetCore.HttpOverrides;
using Umbraco.Extensions;
using Umbraco.Cms.Core.DependencyInjection;
using BaryoDev.Umbraco.Pwa.Services;
using BaryoDev.Umbraco.Pwa.Models;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Stands in for Umbraco Forms. Registered only with the test hooks, which a deployed demo lacks.
if (builder.Configuration["PwaTestHooks"] == "true")
{
    builder.Services.AddSingleton<FakeFormHandler>();
    builder.Services.AddSingleton<IPwaFormSubmissionHandler>(sp => sp.GetRequiredService<FakeFormHandler>());
}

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

if (builder.Configuration["PwaTestHooks"] == "true")
{
    app.Use(async (context, next) =>
    {
        if (HttpMethods.IsGet(context.Request.Method)) SyncHooks.Count(context.Request.Path.Value ?? string.Empty);
        await next();
    });

    // Lets a test hand out tokens the server will call expired, and answer a replay with a page
    // that is not the site's own, the way a captive portal does.
    app.Use(async (context, next) =>
    {
        var handler = context.RequestServices.GetService<FakeFormHandler>();
        var path = context.Request.Path.Value ?? string.Empty;

        if (handler is not null && HttpMethods.IsPost(context.Request.Method)
            && path.Equals("/umbraco/pwa/api/forms-sync", StringComparison.OrdinalIgnoreCase)
            && handler.TakeHtmlReply())
        {
            await Results.Text("<html><body>Sign in to the network</body></html>", "text/html").ExecuteAsync(context);
            return;
        }

        if (handler is not null && HttpMethods.IsPost(context.Request.Method)
            && path.Equals("/umbraco/pwa/api/forms-sync", StringComparison.OrdinalIgnoreCase)
            && handler.TakeBadGateway())
        {
            await Results.Text("<html><body>Bad gateway</body></html>", "text/html", statusCode: 502).ExecuteAsync(context);
            return;
        }

        if (handler is not null && HttpMethods.IsGet(context.Request.Method)
            && path.Equals("/umbraco/pwa/api/forms-sync/token", StringComparison.OrdinalIgnoreCase)
            && handler.TakeTokenDelay(out var delay))
        {
            await Task.Delay(delay);
        }

        if (handler is not null && HttpMethods.IsGet(context.Request.Method)
            && path.Equals("/umbraco/pwa/api/forms-sync/token", StringComparison.OrdinalIgnoreCase)
            && handler.TakeExpiredToken())
        {
            await Results.Json(new { token = "expired-token" }).ExecuteAsync(context);
            return;
        }

        await next();
    });
}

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

// Hooks for the content sync browser tests. Mapped only when PwaTestHooks is set, which the browser
// test fixture does and a deployed demo does not: they publish content and read request counts.
if (builder.Configuration["PwaTestHooks"] == "true")
{
    // Counts every GET by path, so a test can tell a page that was fetched from one that was not.
    app.MapGet("/test-hooks/hits", (string path) => Results.Json(new { count = SyncHooks.Hits(path) }));
    app.MapPost("/test-hooks/hits-reset", () =>
    {
        SyncHooks.ResetHits();
        return Results.Ok();
    });

    // Makes sure a home root exists and that a publish is listed at once rather than after the
    // settle window. The window is internal to the package, so it is set by reflection.
    app.MapPost("/test-hooks/prepare", async (IServiceProvider services) =>
    {
        var settleType = typeof(BaryoDev.Umbraco.Pwa.PwaOptions).Assembly
            .GetType("BaryoDev.Umbraco.Pwa.Controllers.PwaChangesSettle")!;
        settleType.GetProperty("Window")!.SetValue(services.GetRequiredService(settleType), TimeSpan.Zero);

        await SyncHooks.EnsureAsync(services);
        return Results.Ok();
    });

    app.MapPost("/test-hooks/publish", async (IServiceProvider services, string name) =>
    {
        await SyncHooks.EnsureAsync(services);
        return Results.Json(new { url = await SyncHooks.PublishAsync(services, name) });
    });

    // Stands in for the changes endpoint, answering whatever list the test set.
    app.MapPost("/test-hooks/stub-urls", (HttpRequest request) =>
    {
        SyncHooks.StubUrls = request.Query["u"].Select(u => u!).ToList();
        return Results.Ok();
    });

    app.MapGet("/test-hooks/changes-stub", (string? since) =>
    {
        SyncHooks.StubSince.Add(since ?? string.Empty);
        return Results.Json(
            new { mark = "stub-" + SyncHooks.StubSince.Count, urls = SyncHooks.StubUrls, truncated = false },
            statusCode: 200);
    });

    app.MapPost("/test-hooks/stub-reset", () =>
    {
        SyncHooks.StubUrls = [];
        SyncHooks.StubSince.Clear();
        SyncHooks.StubVersion = 1;
        SyncHooks.StubFlaky = true;
        SyncHooks.CachedServed = 0;
        return Results.Ok();
    });

    // Changes what the "mutable" page says and whether the "flaky" page answers 500.
    app.MapPost("/test-hooks/stub-state", (int version, bool flaky) =>
    {
        SyncHooks.StubVersion = version;
        SyncHooks.StubFlaky = flaky;
        return Results.Ok();
    });

    app.MapGet("/test-hooks/stub-since",() => Results.Json(SyncHooks.StubSince));

    app.MapGet("/sync-stub/{name}", async (string name, HttpContext context) =>
    {
        switch (name)
        {
            case "flaky":
                if (SyncHooks.StubFlaky) return Results.Text("flaky", statusCode: 500);
                break;
            case "mutable":
                return Results.Text(
                    "<!doctype html><html><body>mutable version " + SyncHooks.StubVersion + "</body></html>",
                    "text/html; charset=utf-8");
            case "cached":
                // Cacheable by the browser for a day, with a body that is new on every request.
                context.Response.Headers.CacheControl = "public, max-age=86400";
                return Results.Text(
                    "<!doctype html><html><body>cached body " + Interlocked.Increment(ref SyncHooks.CachedServed) + "</body></html>",
                    "text/html; charset=utf-8");
            case "chunk-5":
                // No Content-Length, so the worker cannot decide from a header.
                context.Response.ContentType = "text/html; charset=utf-8";
                for (var i = 0; i < 9; i++)
                {
                    await context.Response.WriteAsync(new string('x', 100_000));
                    await context.Response.Body.FlushAsync();
                }

                return Results.Empty;
            case "boom":
                return Results.Text("boom", statusCode: 500);
            case "busy":
                return Results.Text("busy", statusCode: 429);
            case "private":
                context.Response.Headers.CacheControl = "private";
                break;
            case "vary":
                context.Response.Headers.Vary = "Cookie";
                break;
            case "cookie":
                return Results.Text(
                    "<!doctype html><html><body>cookie header: ["
                        + context.Request.Headers.Cookie.ToString() + "]</body></html>",
                    "text/html; charset=utf-8");
            case "big":
                return Results.Text(new string('x', 1_500_000), "text/html; charset=utf-8");
        }

        // Pages named fat-* are large enough that a handful exceed the run budget.
        if (name.StartsWith("fat-", StringComparison.Ordinal))
            return Results.Text("<!doctype html><html><body>" + new string('x', 900_000) + "</body></html>", "text/html; charset=utf-8");

        return Results.Text($"<!doctype html><html><body><h1>stub page {name}</h1></body></html>", "text/html; charset=utf-8");
    });

    // The worker as it is with ContentSync on, asking the stub instead of the real endpoint.
    app.MapGet("/sync-stub-sw.js", (IPwaAssetGenerator generator) =>
        Results.Text(
            Switched(
                generator.ServiceWorker(),
                "const SYNC_URL = \"/umbraco/pwa/api/changes\";",
                "const SYNC_URL = \"/test-hooks/changes-stub\";"),
            "text/javascript"));

    // The client as it is with ContentSync off, built from the same configuration.
    app.MapGet("/sync-off-client.js", (IConfiguration configuration) =>
    {
        var options = configuration.GetSection(BaryoDev.Umbraco.Pwa.PwaOptions.SectionName)
            .Get<BaryoDev.Umbraco.Pwa.PwaOptions>() ?? new BaryoDev.Umbraco.Pwa.PwaOptions();
        options.ServiceWorker.ContentSync.Enabled = false;

        var type = typeof(BaryoDev.Umbraco.Pwa.PwaOptions).Assembly
            .GetType("BaryoDev.Umbraco.Pwa.Services.PwaAssetGenerator")!;
        var generator = (IPwaAssetGenerator)Activator.CreateInstance(
            type, new FixedOptionsMonitor<BaryoDev.Umbraco.Pwa.PwaOptions>(options))!;

        return Results.Text(generator.Client(), "text/javascript");
    });

    // The worker as it is with ContentSync off, built from the same configuration.
    app.MapGet("/sync-off-sw.js", (IConfiguration configuration) =>
    {
        var options = configuration.GetSection(BaryoDev.Umbraco.Pwa.PwaOptions.SectionName)
            .Get<BaryoDev.Umbraco.Pwa.PwaOptions>() ?? new BaryoDev.Umbraco.Pwa.PwaOptions();
        options.ServiceWorker.ContentSync.Enabled = false;

        var type = typeof(BaryoDev.Umbraco.Pwa.PwaOptions).Assembly
            .GetType("BaryoDev.Umbraco.Pwa.Services.PwaAssetGenerator")!;
        var generator = (IPwaAssetGenerator)Activator.CreateInstance(
            type, new FixedOptionsMonitor<BaryoDev.Umbraco.Pwa.PwaOptions>(options))!;
        var worker = generator.ServiceWorker();

        if (worker.Contains("periodicsync"))
            throw new InvalidOperationException("The worker built with ContentSync off still has the handler.");

        return Results.Text(worker, "text/javascript");
    });

    // The two scripts as they are with FormSync off, built from the same configuration, so a test
    // can compare them with the ones served with it on.
    app.MapGet("/forms-off-client.js", (IConfiguration configuration) =>
        Results.Text(FormsOffGenerator(configuration).Client(), "text/javascript"));

    app.MapGet("/forms-off-sw.js", (IConfiguration configuration) =>
        Results.Text(FormsOffGenerator(configuration).ServiceWorker(), "text/javascript"));

    // A page shaped like Umbraco Forms output: a hidden FormId, the antiforgery fields, and three
    // forms that differ only in whether the client may queue them.
    app.MapGet("/forms-test", () => Results.Text(
        """
        <!doctype html><html><head><meta charset="utf-8"><title>Forms</title></head><body>
        <h1>Forms</h1>
        <div id="contact-wrap"><form id="contact" method="post" action="/forms-test/post">
          <input type="hidden" name="FormId" value="contact">
          <input type="hidden" name="__RequestVerificationToken" value="antiforgery-secret">
          <input type="hidden" name="ufprt" value="ufprt-secret">
          <input type="text" name="name">
          <input type="text" name="email">
          <input type="password" name="password">
          <input type="text" name="memo" autocomplete="off">
          <input type="text" name="card" autocomplete="cc-number">
          <input type="text" name="code" autocomplete="one-time-code">
          <input type="text" name="fresh" autocomplete="new-password">
          <input type="text" name="current" autocomplete="current-password">
          <div autocomplete="off"><input type="text" name="nested"></div>
          <button type="submit">Send</button>
        </form></div>
        <div><form id="buttons" method="post" action="/forms-test/post">
          <input type="hidden" name="FormId" value="buttons">
          <input type="text" name="name">
          <input type="text" name="name">
          <button type="submit" name="intent" value="send">Send</button>
          <button type="submit" name="intent" value="draft">Draft</button>
        </form></div>
        <div><form id="private" method="post" action="/forms-test/post" autocomplete="off">
          <input type="hidden" name="FormId" value="private">
          <input type="text" name="name">
          <button type="submit">Send</button>
        </form></div>
        <div><form id="validated" method="post" action="/forms-test/post">
          <input type="hidden" name="FormId" value="validated">
          <input type="text" name="name">
          <button type="submit">Send</button>
        </form></div>
        <script>
          document.getElementById('validated').addEventListener('submit', function (e) { e.preventDefault(); });
        </script>
        <div><form id="upload" method="post" action="/forms-test/post" enctype="multipart/form-data">
          <input type="hidden" name="FormId" value="upload">
          <input type="text" name="name">
          <input type="file" name="attachment">
          <button type="submit">Send</button>
        </form></div>
        <div><form id="captcha" method="post" action="/forms-test/post">
          <input type="hidden" name="FormId" value="captcha">
          <input type="text" name="name">
          <div class="g-recaptcha" data-sitekey="test-key"></div>
          <button type="submit">Send</button>
        </form></div>
        <div><form id="outside" method="post" action="/forms-test/post" enctype="multipart/form-data">
          <input type="hidden" name="FormId" value="outside">
          <input type="text" name="name">
          <button type="submit">Send</button>
        </form></div>
        <input type="file" name="attachment" form="outside">
        <script src="/baryodev-pwa.js" defer></script>
        </body></html>
        """,
        "text/html; charset=utf-8"));

    app.MapPost("/forms-test/post", () => Results.Text("posted normally"));

    app.MapGet("/test-hooks/forms/calls", (FakeFormHandler handler) => Results.Json(handler.Calls.ToArray()));

    app.MapPost("/test-hooks/forms/reset", (FakeFormHandler handler) =>
    {
        handler.Reset();
        return Results.Ok();
    });

    app.MapPost("/test-hooks/forms/html-replies", (FakeFormHandler handler, int count) =>
    {
        handler.SetHtmlReplies(count);
        return Results.Ok();
    });

    app.MapPost("/test-hooks/forms/expired-tokens", (FakeFormHandler handler, int count) =>
    {
        handler.SetExpiredTokens(count);
        return Results.Ok();
    });

    app.MapPost("/test-hooks/forms/bad-gateways", (FakeFormHandler handler, int count) =>
    {
        handler.SetBadGateways(count);
        return Results.Ok();
    });

    app.MapPost("/test-hooks/forms/token-delay", (FakeFormHandler handler, int count) =>
    {
        handler.SetTokenDelays(count);
        return Results.Ok();
    });

    app.MapPost("/test-hooks/forms/mode",(FakeFormHandler handler, string value) =>
    {
        handler.Mode = value;
        return Results.Ok();
    });
}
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

static IPwaAssetGenerator FormsOffGenerator(IConfiguration configuration)
{
    var options = configuration.GetSection(BaryoDev.Umbraco.Pwa.PwaOptions.SectionName)
        .Get<BaryoDev.Umbraco.Pwa.PwaOptions>() ?? new BaryoDev.Umbraco.Pwa.PwaOptions();
    options.FormSync.Enabled = false;

    var type = typeof(BaryoDev.Umbraco.Pwa.PwaOptions).Assembly
        .GetType("BaryoDev.Umbraco.Pwa.Services.PwaAssetGenerator")!;
    return (IPwaAssetGenerator)Activator.CreateInstance(
        type, new FixedOptionsMonitor<BaryoDev.Umbraco.Pwa.PwaOptions>(options))!;
}

// Records every submission it is given. Mode "invalid" answers with field errors and anything else
// accepts, so a test can choose the outcome the visitor sees.
sealed class FakeFormHandler : IPwaFormSubmissionHandler
{
    public System.Collections.Concurrent.ConcurrentQueue<object> Calls { get; private set; } = new();

    public volatile string Mode = "accept";

    private int _htmlReplies;
    private int _expiredTokens;
    private int _badGateways;
    private int _tokenDelays;

    public void Reset()
    {
        Calls = new();
        Mode = "accept";
        Interlocked.Exchange(ref _htmlReplies, 0);
        Interlocked.Exchange(ref _expiredTokens, 0);
        Interlocked.Exchange(ref _badGateways, 0);
        Interlocked.Exchange(ref _tokenDelays, 0);
    }

    public void SetBadGateways(int count) => Interlocked.Exchange(ref _badGateways, count);

    public void SetTokenDelays(int count) => Interlocked.Exchange(ref _tokenDelays, count);

    public bool TakeBadGateway() => Take(ref _badGateways);

    public bool TakeTokenDelay(out TimeSpan delay)
    {
        delay = TimeSpan.FromSeconds(6);
        return Take(ref _tokenDelays);
    }

    public void SetHtmlReplies(int count) => Interlocked.Exchange(ref _htmlReplies, count);

    public void SetExpiredTokens(int count) => Interlocked.Exchange(ref _expiredTokens, count);

    public bool TakeHtmlReply() => Take(ref _htmlReplies);

    public bool TakeExpiredToken() => Take(ref _expiredTokens);

    private static bool Take(ref int counter)
    {
        while (true)
        {
            var current = Volatile.Read(ref counter);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref counter, current - 1, current) == current) return true;
        }
    }

    public Task<PwaFormSubmissionResult> SubmitAsync(PwaFormSubmission submission, CancellationToken cancellationToken)
    {
        Calls.Enqueue(new { formId = submission.FormId, values = submission.Values });

        return Task.FromResult(Mode == "invalid"
            ? PwaFormSubmissionResult.Invalid(new Dictionary<string, string[]>
            {
                ["name"] = ["Name is not allowed"],
                ["email"] = ["Email is not valid"],
            })
            : PwaFormSubmissionResult.Accepted());
    }
}

sealed class FixedOptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

static class SyncHooks
{
    private const string Alias = "pwaSyncPage";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> HitCounts = new();
    private static Guid _typeKey;
    private static Guid _templateKey;
    private static bool _ready;

    public static List<string> StubUrls { get; set; } = [];

    public static List<string> StubSince { get; } = [];

    public static int StubVersion = 1;

    public static bool StubFlaky = true;

    public static int CachedServed;

    public static void Count(string path) => HitCounts.AddOrUpdate(path.ToLowerInvariant(), 1, (_, n) => n + 1);

    public static int Hits(string path) => HitCounts.TryGetValue(path.ToLowerInvariant(), out var n) ? n : 0;

    public static void ResetHits() => HitCounts.Clear();

    // The content type, its template and a home root. Pages are roots too, so no allowed-children
    // rule applies, and the home page being first keeps every other root's URL off "/".
    public static async Task EnsureAsync(IServiceProvider services)
    {
        await Gate.WaitAsync();
        try
        {
            if (_ready) return;

            var userKey = Umbraco.Cms.Core.Constants.Security.SuperUserKey;
            var strings = services.GetRequiredService<Umbraco.Cms.Core.Strings.IShortStringHelper>();

            var template = new Umbraco.Cms.Core.Models.Template(strings, "Pwa sync page", Alias)
            {
                Content = "@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage\n"
                    + "<!doctype html><html><body><h1>sync page @Model.Name</h1></body></html>",
            };
            var createdTemplate = await services
                .GetRequiredService<Umbraco.Cms.Core.Services.ITemplateService>()
                .CreateAsync(template, userKey);
            if (!createdTemplate.Success) throw new InvalidOperationException("The test template was not created.");
            _templateKey = createdTemplate.Result!.Key;

            var type = new Umbraco.Cms.Core.Models.ContentType(strings, -1)
            {
                Alias = Alias,
                Name = "Pwa sync page",
                AllowedAsRoot = true,
            };
            type.AllowedTemplates = [createdTemplate.Result!];
            type.SetDefaultTemplate(createdTemplate.Result!);
            var createdType = await services
                .GetRequiredService<Umbraco.Cms.Core.Services.IContentTypeService>()
                .CreateAsync(type, userKey);
            if (!createdType.Success) throw new InvalidOperationException("The test content type was not created.");
            _typeKey = type.Key;

            await PublishCoreAsync(services, "pwa-sync-home");
            _ready = true;
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<string> PublishAsync(IServiceProvider services, string name)
    {
        await PublishCoreAsync(services, name);
        return "/" + name + "/";
    }

    private static async Task PublishCoreAsync(IServiceProvider services, string name)
    {
        var userKey = Umbraco.Cms.Core.Constants.Security.SuperUserKey;

        var created = await services
            .GetRequiredService<Umbraco.Cms.Core.Services.IContentEditingService>()
            .CreateAsync(
                new Umbraco.Cms.Core.Models.ContentEditing.ContentCreateModel
                {
                    ContentTypeKey = _typeKey,
                    ParentKey = null,
                    TemplateKey = _templateKey,
                    Variants = [new Umbraco.Cms.Core.Models.ContentEditing.VariantModel { Name = name }],
                    Properties = [],
                },
                userKey);
        if (!created.Success) throw new InvalidOperationException($"The page {name} was not created: {created.Status}.");

        var published = await services
            .GetRequiredService<Umbraco.Cms.Core.Services.IContentPublishingService>()
            .PublishAsync(
                created.Result.Content!.Key,
                [new Umbraco.Cms.Core.Models.ContentPublishing.CulturePublishScheduleModel { Culture = "*" }],
                userKey);
        if (!published.Success) throw new InvalidOperationException($"The page {name} was not published: {published.Status}.");
    }
}

// Top-level statements generate an internal Program class. WebApplicationFactory<Program> needs it
// public, otherwise a public test fixture cannot derive from the factory.
public partial class Program { }
