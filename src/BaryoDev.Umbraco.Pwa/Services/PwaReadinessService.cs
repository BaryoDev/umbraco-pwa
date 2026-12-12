using BaryoDev.Umbraco.Pwa.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;

namespace BaryoDev.Umbraco.Pwa.Services;

public interface IPwaReadinessService
{
    Task<PwaReadiness> CheckAsync(HttpRequest request, CancellationToken ct = default);
}

/// <summary>
/// Performs PWA readiness checks that can be evaluated safely at application startup,
/// without requiring an active HTTP request.
/// </summary>
internal interface IPwaStartupReadinessService
{
    /// <summary>
    /// Checks whether the configured PWA is ready for installation using only
    /// request-independent checks.
    /// </summary>
    /// <param name="ct">Token used to cancel the readiness check.</param>
    /// <returns>The aggregated PWA readiness result.</returns>
    Task<PwaReadiness> CheckAsync(CancellationToken ct = default);
}

/// <summary>
/// Answers "why is my site not offering to install?" before someone has to ask it.
/// </summary>
/// <remarks>
/// This exists because of a real failure seen during testing: the manifest pointed at icons that
/// returned 404, so Chrome quietly declined to offer installation. Nothing errored, nothing
/// logged, and the only symptom was a banner that never appeared. Every check here is a condition
/// a browser enforces silently.
/// </remarks>
internal class PwaReadinessService : IPwaReadinessService, IPwaStartupReadinessService
{
    private readonly IOptionsMonitor<PwaOptions> _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IWebHostEnvironment _environment;
    private readonly IDocumentUrlService _documentUrls;
    private readonly IPublicAccessService _publicAccess;
    private readonly IServiceScopeFactory? _scopes;

    public PwaReadinessService(
        IOptionsMonitor<PwaOptions> options,
        IHttpClientFactory httpClientFactory,
        IWebHostEnvironment environment,
        IDocumentUrlService documentUrls,
        IPublicAccessService publicAccess,
        IServiceScopeFactory? scopes = null)
    {
        _scopes = scopes;
        _options = options;
        _httpClientFactory = httpClientFactory;
        _environment = environment;
        _documentUrls = documentUrls;
        _publicAccess = publicAccess;
    }

    /// <summary>
    /// Checks whether the current request is served from an installable PWA configuration.
    /// </summary>
    /// <param name="request">
    /// The current HTTP request, used to evaluate request-specific requirements such as
    /// secure-origin availability.
    /// </param>
    /// <param name="ct">Token used to cancel the readiness check.</param>
    /// <returns>The aggregated PWA readiness result.</returns>
    public async Task<PwaReadiness> CheckAsync(
        HttpRequest request,
        CancellationToken ct = default)
    {
        List<PwaCheck> checks = [CreateHttpsCheck(request), CreateForwardedHeadersCheck(request)];

        await AddCommonChecksAsync(checks, _options.CurrentValue, ct);

        return CreateResult(checks);
    }

    /// <summary>
    /// Performs request-independent readiness checks during application startup.
    /// </summary>
    /// <remarks>
    /// The secure-origin check is intentionally omitted because no reliable public request
    /// context exists during startup, particularly when TLS is terminated by a reverse proxy.
    /// </remarks>
    async Task<PwaReadiness> IPwaStartupReadinessService.CheckAsync(
        CancellationToken ct)
    {
        var checks = new List<PwaCheck>();

        await AddCommonChecksAsync(checks, _options.CurrentValue, ct);

        return CreateResult(checks);
    }

    /// <summary>
    /// Checks whether the current request is served from an origin that browsers
    /// consider secure enough to install a PWA.
    /// </summary>
    /// <param name="request">The current HTTP request.</param>
    /// <returns>The secure-origin readiness check.</returns>
    private static PwaCheck CreateHttpsCheck(HttpRequest request)
    {
        return new PwaCheck
        {
            Name = "Served over HTTPS",
            Passed = request.IsHttps || request.Host.Host is "localhost" or "127.0.0.1",
            Detail = request.IsHttps
                ? "Secure origin."
                : request.Host.Host is "localhost" or "127.0.0.1"
                    ? "localhost is treated as a secure origin, so this is fine in development."
                    : "Browsers refuse to register a service worker on an insecure origin. "
                      + "localhost is exempt; a public site is not.",
        };
    }

    /// <summary>
    /// Warns when a proxy says it terminated TLS but the app was never told to believe it.
    /// </summary>
    /// <remarks>
    /// Without UseForwardedHeaders, Request.Scheme is "http" behind a TLS-terminating proxy, and
    /// OpenIddict, which backs the Umbraco login, refuses every non-HTTPS request with ID2083. The
    /// public pages look fine, so the backoffice login is the only symptom and it names OpenIddict.
    ///
    /// When the middleware does run it consumes X-Forwarded-Proto and sets the scheme, so seeing
    /// both an http scheme and the header means it did not run, or did not trust the proxy. The
    /// second case is the one that bites in containers: the proxy is a Docker bridge address, the
    /// default KnownProxies and KnownNetworks reject it, and the middleware silently does nothing.
    /// ForwardedHeadersOptions.KnownNetworks is obsolete on net10.0 and renamed KnownIPNetworks,
    /// a name that does not exist on net9.0, so a fix has to be conditional on the target framework.
    ///
    /// Advisory, because the dashboard is reached through the backoffice, which is what breaks.
    /// </remarks>
    private static PwaCheck CreateForwardedHeadersCheck(HttpRequest request)
    {
        var behindTlsProxy = !request.IsHttps
            && request.Headers["X-Forwarded-Proto"]
                .SelectMany(v => (v ?? "").Split(','))
                .Any(v => v.Trim().Equals("https", StringComparison.OrdinalIgnoreCase));

        return new PwaCheck
        {
            Name = "Forwarded headers",
            Passed = !behindTlsProxy,
            Advisory = true,
            Detail = behindTlsProxy
                ? "This request arrived over HTTP but carries X-Forwarded-Proto: https, so a proxy is "
                  + "terminating TLS and the app is not configured to trust it. The backoffice login "
                  + "will fail with an OpenIddict ID2083 error, and any absolute URL the site generates "
                  + "will use the wrong scheme. Add UseForwardedHeaders before the Umbraco middleware. "
                  + "If it is already there, the proxy address is probably not in KnownProxies or "
                  + "KnownNetworks (KnownIPNetworks on net10.0); in a container it is a Docker bridge "
                  + "address, and the defaults reject it."
                : "No sign of a proxy terminating TLS without the app being told.",
        };
    }

    /// <summary>
    /// Adds readiness checks that do not depend on an active HTTP request.
    /// </summary>
    /// <param name="checks">The collection that receives the generated checks.</param>
    /// <param name="o">The options the checks evaluate.</param>
    /// <param name="ct">Token used to cancel asynchronous checks.</param>
    private async Task AddCommonChecksAsync(
        List<PwaCheck> checks,
        PwaOptions o,
        CancellationToken ct)
    {
        var m = o.Manifest;

        checks.Add(NameCheck(m));
        checks.Add(DisplayCheck(m));

        foreach (var required in new[] { "192x192", "512x512" })
        {
            // sizes is a space separated set, so one icon can legitimately answer for both required
            // sizes with "192x192 512x512". Matching the whole string told such a site its icon was
            // "not configured" while Chrome, which parses it as a token list, installed it happily.
            var icon = m.Icons.FirstOrDefault(i => i.Sizes
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Contains(required, StringComparer.OrdinalIgnoreCase));

            if (icon is null)
            {
                checks.Add(new PwaCheck
                {
                    Name = $"Icon {required}",
                    Passed = false,
                    Detail = $"Not configured. Chrome will not offer to install a site without a {required} icon.",
                });

                continue;
            }

            if (icon.FromMedia)
            {
                checks.Add(new PwaCheck
                {
                    Name = $"Icon {required}",
                    Passed = true,
                    Detail = $"{icon.Src} (made from the chosen media image)",
                });

                continue;
            }

            var (reachable, detail) = await Reachable(icon.Src, ct);

            checks.Add(new PwaCheck
            {
                Name = $"Icon {required}",
                Passed = reachable,
                Detail = reachable
                    ? icon.Src
                    : $"{icon.Src} is not reachable: {detail}",
            });
        }

        checks.Add(StartUrlCheck(m));

        checks.Add(MemberContentCheck(o));
        checks.Add(ImportScriptsCheck(o));

        checks.Add(ScreenshotsCheck(m));
        checks.Add(ShortcutsCheck(m));
        checks.Add(ShareTargetCheck(m));
        if (o.ServiceWorker.ContentSync.Enabled)
            checks.Add(ContentSyncCheck(o));
        if (o.FormSync.Enabled)
            checks.Add(FormsSyncCheck(o));

        checks.Add(new PwaCheck
        {
            Name = "Maskable icon",
            Passed = m.Icons.Any(i => i.Purpose?.Contains("maskable") == true),
            Detail = m.Icons.Any(i => i.Purpose?.Contains("maskable") == true)
                ? "Present."
                : "Optional. Without one, Android crops your icon into a white circle.",
            Advisory = true,
        });
    }

    internal const string NameCheckName = "Manifest has a name";
    internal const string DisplayCheckName = "Display mode is app-like";
    internal const string StartUrlCheckName = "Start URL has content";

    /// <summary>
    /// The three checks an editor on the settings screen can change, each under the settings field
    /// it belongs to. Makes no HTTP request. The start URL check may ask Umbraco about content.
    /// </summary>
    internal List<(string Field, PwaCheck Check)> EditableChecks(PwaOptions options)
    {
        var m = options.Manifest;
        return
        [
            ("name", NameCheck(m)),
            ("display", DisplayCheck(m)),
            ("startUrl", StartUrlCheck(m)),
        ];
    }

    private static PwaCheck NameCheck(PwaManifestOptions m) => new()
    {
        Name = NameCheckName,
        Passed = !string.IsNullOrWhiteSpace(m.Name),
        Detail = string.IsNullOrWhiteSpace(m.Name)
            ? "Set BaryoDev:Pwa:Manifest:Name. Without it the install prompt has nothing to call your app."
            : m.Name!,
    };

    private static PwaCheck DisplayCheck(PwaManifestOptions m) => new()
    {
        Name = DisplayCheckName,
        Passed = m.Display is "standalone" or "fullscreen" or "minimal-ui",
        Detail = m.Display == "browser"
            ? "A display of \"browser\" tells the browser not to treat this as an app, so it will not offer to install it."
            : m.Display,
    };

    private PwaCheck StartUrlCheck(PwaManifestOptions m)
    {
        var (startOk, startDetail) = StartUrlHasContent(m.StartUrl);

        return new PwaCheck
        {
            Name = StartUrlCheckName,
            Passed = startOk,
            Detail = startDetail,
        };
    }

    /// <summary>
    /// Warns when a site has member-protected content that nothing is keeping out of the cache.
    /// </summary>
    /// <remarks>
    /// Cache Storage is scoped to the origin and the browser profile, not to the visitor, so a
    /// member's pages cached there are served to whoever picks the device up next.
    ///
    /// Only warns when the site has actually turned the protection off, because the middleware
    /// handles this by default and a check that nags a correctly configured site is a check people
    /// learn to ignore. It cannot see membership implemented in code rather than through Umbraco's
    /// public access, which is what the SkipPaths documentation is for.
    /// </remarks>
    private PwaCheck MemberContentCheck(PwaOptions o)
    {
        var hasProtectedContent = HasProtectedContent();
        var skip = o.ServiceWorker.SkipPaths;
        var skipCoversOnlyBackoffice = skip.Count <= 1;

        var exposed = hasProtectedContent
            && !o.MarkSignedInResponsesPrivate
            && skipCoversOnlyBackoffice;

        return new PwaCheck
        {
            Name = "Member content stays out of the cache",
            Passed = !exposed,
            Advisory = true,
            Detail = exposed
                ? "This site has member-protected content, MarkSignedInResponsesPrivate is off, "
                  + "and SkipPaths still only excludes the backoffice. Cached pages are shared by "
                  + "everyone who uses the browser, so a member's pages can be served to the next "
                  + "person on that device. Turn the setting back on, or add your member paths to "
                  + "BaryoDev:Pwa:ServiceWorker:SkipPaths."
                : hasProtectedContent
                    ? "Responses for signed-in visitors are marked private, so the worker does not store them."
                    : "No member-protected content configured.",
        };
    }

    /// <summary>
    /// Advisory: Chrome only shows the richer install dialogue on mobile when a narrow
    /// screenshot is declared and on desktop when a wide one is.
    /// </summary>
    private static PwaCheck ScreenshotsCheck(PwaManifestOptions m)
    {
        var invalid = m.Screenshots
            .Where(s => PwaAssetGenerator.CleanFormFactor(s.FormFactor) is null
                && !string.IsNullOrWhiteSpace(s.FormFactor))
            .Select(s => s.FormFactor!)
            .ToList();

        var hasNarrow = m.Screenshots.Any(s => PwaAssetGenerator.CleanFormFactor(s.FormFactor) == "narrow");
        var hasWide = m.Screenshots.Any(s => PwaAssetGenerator.CleanFormFactor(s.FormFactor) == "wide");

        var missing = new List<string>();
        if (!hasNarrow)
            missing.Add("no narrow screenshot, so mobile shows the minimal install prompt");
        if (!hasWide)
            missing.Add("no wide screenshot, so desktop shows the minimal install prompt");

        return new PwaCheck
        {
            Name = "Install screenshots",
            Passed = hasNarrow && hasWide && invalid.Count == 0,
            Advisory = true,
            Detail = invalid.Count > 0
                ? "FormFactor must be \"narrow\" or \"wide\", so these were left out of the manifest: "
                  + string.Join(", ", invalid.Select(v => "'" + v + "'"))
                  + ". Fix BaryoDev:Pwa:Manifest:Screenshots."
                : missing.Count == 0
                    ? "Narrow and wide screenshots are declared."
                    : "Optional. Chrome shows the richer install dialogue on mobile with a narrow "
                      + "screenshot and on desktop with a wide one: "
                      + string.Join("; ", missing)
                      + ". Add them in BaryoDev:Pwa:Manifest:Screenshots.",
        };
    }

    /// <summary>Advisory: names shortcuts left out of the manifest and those without a usable icon.</summary>
    private static PwaCheck ShortcutsCheck(PwaManifestOptions m)
    {
        var configured = m.Shortcuts.Where(s => s is not null).ToList();
        if (configured.Count == 0)
        {
            return new PwaCheck
            {
                Name = "App shortcuts",
                Passed = true,
                Advisory = true,
                Detail = "Optional. None configured. Add them in BaryoDev:Pwa:Manifest:Shortcuts.",
            };
        }

        var dropped = configured
            .Where(s => string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Url))
            .Select(s => string.IsNullOrWhiteSpace(s.Name)
                ? (string.IsNullOrWhiteSpace(s.Url) ? "(no name or url)" : "'" + s.Url + "' (no name)")
                : "'" + s.Name + "' (no url)")
            .ToList();

        var foreignScheme = configured
            .Where(s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Url)
                && PwaAssetGenerator.HasForeignScheme(s.Url))
            .Select(s => "'" + s.Name + "'")
            .ToList();

        var valid = PwaAssetGenerator.ValidShortcuts(m);
        var absolute = valid
            .Where(s => IsAbsoluteHttpUrl(s.Url))
            .Select(s => "'" + s.Name + "'")
            .ToList();
        var outsideScope = valid
            .Where(s => !IsAbsoluteHttpUrl(s.Url) && IsOutsideScope(s.Url, m.Scope))
            .Select(s => "'" + s.Name + "'")
            .ToList();

        var noIcon = valid
            .Where(s => !PwaAssetGenerator.ShortcutIcons(s).Any(HasLargeEnoughSize))
            .Select(s => "'" + s.Name + "'")
            .ToList();

        var notes = new List<string>();
        if (dropped.Count > 0)
            notes.Add("left out of the manifest for a missing name or url: " + string.Join(", ", dropped));
        if (foreignScheme.Count > 0)
            notes.Add("left out of the manifest because the url scheme is not http or https: "
                + string.Join(", ", foreignScheme));
        if (absolute.Count > 0)
            notes.Add("absolute url, and browsers ignore shortcuts on another origin: "
                + string.Join(", ", absolute));
        if (outsideScope.Count > 0)
            notes.Add("url is outside Manifest.Scope '" + m.Scope + "': " + string.Join(", ", outsideScope));
        if (noIcon.Count > 0)
            notes.Add("no 96x96 or larger icon, so Android shows a generic one: " + string.Join(", ", noIcon));

        return new PwaCheck
        {
            Name = "App shortcuts",
            Passed = notes.Count == 0,
            Advisory = true,
            Detail = notes.Count == 0
                ? "Every shortcut has a name, a url and a 96x96 or larger icon."
                : string.Join("; ", notes) + ". Fix BaryoDev:Pwa:Manifest:Shortcuts.",
        };
    }

    /// <summary>Advisory: names a share target left out of the manifest, or one that would share nothing.</summary>
    private static PwaCheck ShareTargetCheck(PwaManifestOptions m)
    {
        const string iosNote = "iOS does not support share targets";

        if (m.ShareTarget is not { } t)
        {
            return new PwaCheck
            {
                Name = "Share target",
                Passed = true,
                Advisory = true,
                Detail = "Optional. None configured. Add one in BaryoDev:Pwa:Manifest:ShareTarget. "
                    + iosNote + ".",
            };
        }

        var notes = new List<string>();
        var action = t.Action?.Trim();
        var method = PwaAssetGenerator.CleanShareMethod(t.Method);
        var actionValid = PwaAssetGenerator.IsValidShareAction(action);

        if (!actionValid)
            notes.Add("Action must be a path on this site starting with one '/', with no scheme and no '//', "
                + "so the share target was left out of the manifest");
        else if (IsOutsideScope(action!, m.Scope))
            notes.Add("Action is outside Manifest.Scope '" + m.Scope + "'");

        if (method is null)
            notes.Add("Method must be GET or POST, so the share target was left out of the manifest");

        var declared = (t.Files ?? new()).Count(f => f is not null);
        var validFiles = PwaAssetGenerator.ValidShareFiles(t).Count;
        var hasFiles = validFiles > 0;
        if (declared > validFiles)
            notes.Add("a file entry needs a Name and at least one Accept value");
        if (hasFiles && method == "GET")
            notes.Add("Files are declared with Method GET, and files need POST, so they were left out of the manifest");

        var p = t.Params ?? new();
        var hasParams = !string.IsNullOrWhiteSpace(p.Title)
            || !string.IsNullOrWhiteSpace(p.Text)
            || !string.IsNullOrWhiteSpace(p.Url);
        if (!hasParams && !hasFiles)
            notes.Add("no Params and no Files are declared, so nothing would be shared");

        return new PwaCheck
        {
            Name = "Share target",
            Passed = notes.Count == 0,
            Advisory = true,
            Detail = notes.Count == 0
                ? "Share target is configured. " + iosNote + "."
                : string.Join("; ", notes) + ". Fix BaryoDev:Pwa:Manifest:ShareTarget. " + iosNote + ".",
        };
    }

    /// <summary>Advisory, shown only with content sync on: what it needs, and whether the scripts that carry it are served.</summary>
    private static PwaCheck ContentSyncCheck(PwaOptions o)
    {
        const string needs = "Content sync needs an installed app in a Chromium browser that grants periodic "
            + "background sync. Other browsers ignore it";

        var served = o.ServeAssets;
        return new PwaCheck
        {
            Name = "Content sync",
            Passed = served,
            Advisory = true,
            Detail = served
                ? needs + "."
                : needs + ". ServeAssets is off, so this package serves neither the service worker nor the "
                    + "client script and nothing registers the sync. Serve both or turn off "
                    + "BaryoDev:Pwa:ServiceWorker:ContentSync:Enabled.",
        };
    }

    /// <summary>Advisory, shown only with forms sync on: whether a handler is registered and any form is listed.</summary>
    private PwaCheck FormsSyncCheck(PwaOptions o)
    {
        var forms = o.FormSync.FormIds
            .Where(i => !string.IsNullOrWhiteSpace(i) && i.Length <= 200)
            .Distinct(StringComparer.Ordinal)
            .Count();

        // Registration is asked of the container, so the handler is never built and a constructor
        // that throws cannot break the dashboard.
        var hasHandler = false;
        if (_scopes is not null)
        {
            using var scope = _scopes.CreateScope();
            hasHandler = scope.ServiceProvider.GetService<IServiceProviderIsService>()
                ?.IsService(typeof(IPwaFormSubmissionHandler)) == true;
        }

        var problems = new List<string>();
        if (!hasHandler)
            problems.Add("No IPwaFormSubmissionHandler is registered, so every replayed submission is answered 501 "
                + "and nothing is saved. Register one with services.AddScoped or AddTransient");
        if (forms == 0)
            problems.Add("BaryoDev:Pwa:FormSync:FormIds is empty, so no form is queued");

        return new PwaCheck
        {
            Name = "Forms sync",
            Passed = problems.Count == 0,
            Advisory = true,
            Detail = problems.Count == 0
                ? $"A handler is registered and {forms} {(forms == 1 ? "form is" : "forms are")} listed."
                : string.Join(". ", problems) + ".",
        };
    }

    private static bool IsAbsoluteHttpUrl(string url) =>
        url.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || url.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || url.Trim().StartsWith("//", StringComparison.Ordinal);

    private static bool IsOutsideScope(string url, string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
            return false;

        var path = url.Trim();
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
            path = path[..cut];
        if (!path.StartsWith('/'))
            path = "/" + path;

        var prefix = scope.Trim();
        if (!prefix.StartsWith('/'))
            prefix = "/" + prefix;
        if (!prefix.EndsWith('/'))
            prefix += "/";

        return !(path + "/").StartsWith(prefix, StringComparison.Ordinal);
    }

    private static bool HasLargeEnoughSize(PwaIcon icon)
    {
        foreach (var size in (icon.Sizes ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (size.Equals("any", StringComparison.OrdinalIgnoreCase))
                return true;

            var parts = size.ToLowerInvariant().Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h)
                && w >= 96 && h >= 96)
                return true;
        }

        return false;
    }

    /// <summary>Reports ImportScripts entries the worker dropped for not being root-relative paths.</summary>
    private static PwaCheck ImportScriptsCheck(PwaOptions o)
    {
        var dropped = o.ServiceWorker.ImportScripts
            .Where(s => !PwaAssetGenerator.IsValidImportScript(s))
            .Select(s => s ?? "(null)")
            .ToList();

        return new PwaCheck
        {
            Name = "Imported worker scripts are valid",
            Passed = dropped.Count == 0,
            Advisory = true,
            Detail = dropped.Count == 0
                ? "Every ImportScripts entry is a root-relative path, or none are set."
                : "Dropped from the service worker because they are not a same-origin path "
                  + "starting with a single \"/\": " + string.Join(", ", dropped.Select(d => "'" + d + "'"))
                  + ". Fix BaryoDev:Pwa:ServiceWorker:ImportScripts.",
        };
    }

    /// <summary>Whether Umbraco has any public access rules at all.</summary>
    private bool HasProtectedContent()
    {
        try
        {
            return _publicAccess.GetAll().Any();
        }
        catch
        {
            // Never fail the whole preflight because one lookup threw.
            return false;
        }
    }

    /// <summary>
    /// Aggregates individual readiness checks into the final PWA readiness result.
    /// </summary>
    /// <param name="checks">The completed readiness checks.</param>
    /// <returns>
    /// A readiness result that is installable when every non-advisory check has passed.
    /// </returns>
    private static PwaReadiness CreateResult(List<PwaCheck> checks)
    {
        return new PwaReadiness
        {
            Installable = checks
                .Where(c => !c.Advisory)
                .All(c => c.Passed),
            Checks = checks,
        };
    }

    /// <summary>
    /// Checks whether a configured PWA icon can be reached.
    /// </summary>
    /// <remarks>
    /// Relative paths are resolved directly against the web root. Absolute HTTP and HTTPS
    /// URLs are probed remotely because they may point to externally hosted assets.
    /// </remarks>
    /// <param name="src">The configured icon source.</param>
    /// <param name="ct">Token used to cancel a remote probe.</param>
    /// <returns>
    /// A tuple indicating whether the icon is reachable and a diagnostic description.
    /// </returns>
    private async Task<(bool Ok, string Detail)> Reachable(string src, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(src)) return (false, "no source set");

        // A leading slash is a site-relative path, but on Unix Uri.TryCreate happily parses
        // "/icon.png" as an absolute file:// URI, so testing IsAbsoluteUri alone sends the common
        // case down the HTTP branch and it fails with "the 'file' scheme is not supported".
        // Platform-dependent, and only on Linux and macOS: exactly where this ships.
        Uri? remote = null;
        if (!src.StartsWith('/')
            && Uri.TryCreate(src, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            remote = parsed;
        }

        if (remote is null)
        {
            // The image pipeline's icon URLs carry a query string, and media file names arrive
            // percent-encoded. Neither is part of the file's name on disk.
            var path = src.Split('?', '#')[0];
            // An encoded slash stays encoded, as ASP.NET Core serves it, so it names no folder.
            var relative = string.Join("%2F",
                System.Text.RegularExpressions.Regex.Split(path.StartsWith('/') ? path[1..] : path, "%2f", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    .Select(Uri.UnescapeDataString));
            var file = _environment.WebRootFileProvider.GetFileInfo(relative);

            return file.Exists
                ? (true, $"{file.Length / 1024}KB on disk")
                : (false, "no such file under wwwroot");
        }

        try
        {
            // The named client, which refuses to connect to anything off the public internet.
            // Not disposed: the factory owns its lifetime and disposing it here defeats the
            // handler pooling it exists to provide.
            var client = _httpClientFactory.CreateClient(PwaIconProbe.ClientName);

            using var response = await client.GetAsync(remote, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!response.IsSuccessStatusCode) return (false, $"HTTP {(int)response.StatusCode}");

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            return mediaType.StartsWith("image/")
                ? (true, mediaType)
                : (false, $"served as {mediaType}, not an image");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.InnerException is NonPublicAddressException)
        {
            // Worth naming, because it is the one failure the site owner caused and can fix. It
            // discloses nothing: they configured the address.
            return (false, "it is not a public address, so a visitor's browser could not load it either");
        }
        catch (TaskCanceledException)
        {
            return (false, $"it did not answer within {PwaIconProbe.Timeout.TotalSeconds:0} seconds");
        }
        catch (Exception)
        {
            // Deliberately not the exception message. This detail is rendered in the backoffice
            // and written to the application log, and HttpClient messages name hosts, ports and
            // TLS particulars. "Could not be reached" is everything a site owner can act on.
            return (false, "it could not be reached");
        }
    }

    /// <summary>
    /// Checks the installed app will open on something.
    /// </summary>
    /// <remarks>
    /// Found on a real iPhone. Add to Home Screen succeeded, every other check was green, and the
    /// app opened on Umbraco's "your website doesn't contain any published content yet" page,
    /// because StartUrl defaults to "/" and nothing was published there.
    ///
    /// This is a worse failure than the missing icons that created this service. A missing icon is
    /// loud, since Chrome refuses to install. A bad start URL is silent: installation succeeds and
    /// the fault only shows the first time somebody taps the icon.
    ///
    /// No HTTP self-request here, for the reasons in Reachable below. A static file is checked on
    /// disk, and anything else is asked of Umbraco directly, which is a question only a CMS-side
    /// package can answer.
    /// </remarks>
    private (bool Ok, string Detail) StartUrlHasContent(string startUrl)
    {
        var path = string.IsNullOrWhiteSpace(startUrl) ? "/" : startUrl.Trim();

        // Query strings and fragments are not part of the route.
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0) path = path[..cut];
        if (path.Length == 0) path = "/";

        // A static file under wwwroot is a legitimate start URL and needs no CMS lookup.
        if (path != "/")
        {
            var file = _environment.WebRootFileProvider.GetFileInfo(path.TrimStart('/'));
            if (file.Exists) return (true, $"{path} is served from wwwroot.");
        }

        try
        {
            // IDocumentUrlService is the one route API present unchanged across Umbraco 16, 17
            // and 18. IPublishedContentCache.GetByRoute and GetAtRoot were obsoleted in 16 and
            // removed in 17, so using those would have needed conditional compilation.
            if (!_documentUrls.HasAny())
            {
                return (false, path == "/"
                    ? "Start URL is the site root, but nothing is published, so the installed app "
                      + "opens on Umbraco's default page. Publish a home page, or point "
                      + "BaryoDev:Pwa:Manifest:StartUrl at a page that exists."
                    : $"{path} cannot resolve because nothing is published yet.");
            }

            var key = _documentUrls.GetDocumentKeyByRoute(path, null, null, false);

            if (key is not null) return (true, $"{path} resolves to published content.");

            return (false, path == "/"
                ? "Start URL is the site root, but no published page answers it, so the installed "
                  + "app opens on Umbraco's default page. Publish a home page, or point "
                  + "BaryoDev:Pwa:Manifest:StartUrl at a page that exists."
                : $"{path} is not a file under wwwroot and does not resolve to published content, "
                  + "so the installed app opens on a 404.");
        }
        catch (Exception ex)
        {
            // Never fail the whole preflight because one lookup threw.
            return (true, $"Could not be checked: {ex.GetType().Name}.");
        }
    }

}
