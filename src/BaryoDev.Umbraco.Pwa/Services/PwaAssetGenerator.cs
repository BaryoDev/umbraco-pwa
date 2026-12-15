using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace BaryoDev.Umbraco.Pwa.Services;

public interface IPwaAssetGenerator
{
    string Manifest();


    string ServiceWorker();

    /// <summary>Builds the service worker for a site mounted at <paramref name="pathBase"/>.</summary>
    /// <remarks>
    /// An overload with a default implementation, for the same reason as <see cref="Client(string)"/>:
    /// an outside class that implements only <see cref="ServiceWorker()"/> still compiles and keeps
    /// producing the root-relative worker it produced before.
    /// </remarks>
    string ServiceWorker(string pathBase) => ServiceWorker();

    /// <summary>Builds the client script for a site served at a domain root.</summary>
    string Client();

    /// <summary>Builds the client script for a site mounted at <paramref name="pathBase"/>.</summary>
    /// <remarks>
    /// A second method rather than an optional parameter on the first. Adding a default argument
    /// would have rewritten <c>Client()</c> in place, which the API approval rules count as a
    /// major, and this is a bug fix. An overload is an addition, so it lands as a minor and no
    /// existing call site changes meaning.
    ///
    /// It carries a default implementation so an outside class that implements only
    /// <see cref="Client()"/> still compiles. That implementation ignores the path base and
    /// returns the root-relative script, which is exactly what such a class produced before this
    /// overload existed, so it degrades to the old behaviour rather than failing to build.
    /// </remarks>
    string Client(string pathBase) => Client();
}

/// <summary>
/// Renders the manifest, the service worker and the client script from configuration.
/// The service worker is a direct port of <c>@baryodev/pwa-kit</c>'s generator, so a site running
/// this package and a site running the npm package get byte-comparable caching behaviour.
/// </summary>
internal class PwaAssetGenerator : IPwaAssetGenerator
{
    /// <summary>
    /// The client modes the spec defines. Anything else is dropped rather than written out, because
    /// a browser silently ignores a launch_handler it cannot parse, so a typo would otherwise look
    /// exactly like the feature working.
    /// </summary>
    private static readonly string[] KnownLaunchHandlers =
        ["auto", "focus-existing", "navigate-existing", "navigate-new"];

    private static object? LaunchHandler(string? value)
    {
        var cleaned = value?.Trim().ToLowerInvariant();
        return cleaned is not null && KnownLaunchHandlers.Contains(cleaned)
            ? new { client_mode = cleaned }
            : null;
    }

    internal static readonly string[] KnownOrientations =
    [
        "any", "natural", "landscape", "landscape-primary", "landscape-secondary",
        "portrait", "portrait-primary", "portrait-secondary",
    ];

    /// <summary>The orientation lowercased and trimmed when the spec defines it, otherwise null.</summary>
    internal static string? CleanOrientation(string? value)
    {
        var cleaned = value?.Trim().ToLowerInvariant();
        return cleaned is not null && KnownOrientations.Contains(cleaned) ? cleaned : null;
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private readonly IOptionsMonitor<PwaOptions> _options;

    public PwaAssetGenerator(IOptionsMonitor<PwaOptions> options) => _options = options;

    /// <summary>
    /// Whether a share target action is a path on this site: one leading slash, no "//", no scheme,
    /// no fragment, and nothing a browser could read as another URL.
    /// </summary>
    internal static bool IsValidShareAction(string? value)
    {
        if (string.IsNullOrEmpty(value) || value[0] != '/')
        {
            return false;
        }

        if (value.Length > 1 && value[1] == '/')
        {
            return false;
        }

        return !value.Any(c => c == '\\' || c == '#' || IsSpaceOrControl(c));
    }

    /// <summary>Whether a character is whitespace or a control character.</summary>
    internal static bool IsSpaceOrControl(char c) => char.IsWhiteSpace(c) || char.IsControl(c);

    /// <summary>"GET" or "POST" in upper case, or null for anything else.</summary>
    internal static string? CleanShareMethod(string? value)
    {
        var cleaned = value?.Trim().ToUpperInvariant();
        return cleaned is "GET" or "POST" ? cleaned : null;
    }

    /// <summary>The share target when its action and method are usable, otherwise null.</summary>
    internal static PwaShareTarget? ValidShareTarget(PwaManifestOptions m) =>
        m.ShareTarget is { } t && IsValidShareAction(t.Action?.Trim()) && CleanShareMethod(t.Method) is not null
            ? t
            : null;

    /// <summary>Files with a field name and at least one accept entry, blank entries removed.</summary>
    internal static List<(string Name, List<string> Accept)> ValidShareFiles(PwaShareTarget t) =>
        (t.Files ?? new())
        .Where(f => f is not null && !string.IsNullOrWhiteSpace(f.Name))
        .Select(f => (Name: f.Name!.Trim(),
            Accept: (f.Accept ?? new()).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToList()))
        .Where(f => f.Accept.Count > 0)
        .ToList();

    private static string? NonBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static object? ShareTarget(PwaManifestOptions m)
    {
        if (ValidShareTarget(m) is not { } t)
        {
            return null;
        }

        var post = CleanShareMethod(t.Method) == "POST";
        var files = post ? ValidShareFiles(t) : new();
        var p = t.Params ?? new();

        return new
        {
            action = t.Action!.Trim(),
            method = post ? "POST" : "GET",
            enctype = post
                ? (files.Count > 0 ? "multipart/form-data" : "application/x-www-form-urlencoded")
                : null,
            @params = new
            {
                title = NonBlank(p.Title),
                text = NonBlank(p.Text),
                url = NonBlank(p.Url),
                files = files.Count > 0
                    ? files.Select(f => new { name = f.Name, accept = f.Accept })
                    : null,
            },
        };
    }

    public string Manifest()
    {
        var m = _options.CurrentValue.Manifest;
        var name = string.IsNullOrWhiteSpace(m.Name) ? "App" : m.Name!;

        return JsonSerializer.Serialize(new
        {
            name,
            short_name = string.IsNullOrWhiteSpace(m.ShortName) ? name : m.ShortName,
            description = m.Description,
            start_url = m.StartUrl,
            scope = string.IsNullOrWhiteSpace(m.Scope) ? null : m.Scope,
            display = m.Display,
            theme_color = m.ThemeColor,
            background_color = m.BackgroundColor,
            orientation = CleanOrientation(m.Orientation),
            launch_handler = LaunchHandler(m.LaunchHandler),
            icons = m.Icons.Select(i => new
            {
                src = i.Src,
                sizes = i.Sizes,
                type = i.Type,
                purpose = i.Purpose,
            }),
            screenshots = m.Screenshots.Count == 0
                ? null
                : m.Screenshots.Select(s => new
                {
                    src = s.Src,
                    sizes = s.Sizes,
                    type = s.Type,
                    form_factor = CleanFormFactor(s.FormFactor),
                    label = string.IsNullOrWhiteSpace(s.Label) ? null : s.Label,
                }),
            shortcuts = ValidShortcuts(m) is { Count: > 0 } shortcuts
                ? shortcuts.Select(s => new
                {
                    name = s.Name,
                    short_name = string.IsNullOrWhiteSpace(s.ShortName) ? null : s.ShortName,
                    description = string.IsNullOrWhiteSpace(s.Description) ? null : s.Description,
                    url = s.Url,
                    icons = ShortcutIcons(s) is { Count: > 0 } shortcutIcons
                        ? shortcutIcons.Select(i => new
                        {
                            src = i.Src,
                            sizes = i.Sizes,
                            type = i.Type,
                            purpose = i.Purpose,
                        })
                        : null,
                })
                : null,
            share_target = ShareTarget(m),
        }, Json);
    }

    /// <summary>
    /// Shortcuts with both a name and a url whose scheme, if any, is http or https. The rest are
    /// dropped, as with launch_handler.
    /// </summary>
    internal static List<PwaShortcut> ValidShortcuts(PwaManifestOptions m) =>
        m.Shortcuts.Where(s => s is not null
            && !string.IsNullOrWhiteSpace(s.Name)
            && !string.IsNullOrWhiteSpace(s.Url)
            && !HasForeignScheme(s.Url)).ToList();

    /// <summary>The icons of a shortcut that have a source. Blank ones are dropped.</summary>
    internal static List<PwaIcon> ShortcutIcons(PwaShortcut s) =>
        s.Icons.Where(i => i is not null && !string.IsNullOrWhiteSpace(i.Src)).ToList();

    /// <summary>Whether a url has a scheme other than http or https, such as javascript: or data:.</summary>
    internal static bool HasForeignScheme(string url)
    {
        var u = url.Trim();
        var colon = u.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        var scheme = u[..colon];
        if (scheme.Any(c => c is '/' or '?' or '#'))
        {
            return false;
        }

        return !scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The form factors the spec defines. Anything else is dropped, as with launch_handler.</summary>
    internal static string? CleanFormFactor(string? value)
    {
        var cleaned = value?.Trim().ToLowerInvariant();
        return cleaned is "narrow" or "wide" ? cleaned : null;
    }

    /// <summary>
    /// Whether a configured import is a same-origin root-relative path: one leading slash, not
    /// two, and nothing that could end the string literal or be read as another URL.
    /// </summary>
    internal static bool IsValidImportScript(string? value)
    {
        if (string.IsNullOrEmpty(value) || value[0] != '/')
        {
            return false;
        }

        if (value.Length > 1 && value[1] == '/')
        {
            return false;
        }

        return !value.Any(c => c == '"' || c == '\\' || char.IsWhiteSpace(c) || char.IsControl(c));
    }

    internal static List<string> ValidImportScripts(PwaServiceWorkerOptions sw) =>
        sw.ImportScripts.Where(IsValidImportScript).Select(s => s!).ToList();

    public string ServiceWorker() => ServiceWorker(string.Empty);

    /// <summary>Builds the service worker.</summary>
    /// <param name="pathBase">
    /// The application's path base, with no trailing slash. Empty for a site at a domain root.
    /// </param>
    /// <remarks>
    /// The worker compares against <c>URL.pathname</c>, which includes the path base, so every
    /// root-relative path it holds has to be written under it. Without that, a site at
    /// <c>/app</c> cached its own backoffice, treated its API as a plain asset, and precached the
    /// domain root instead of the site. Configured paths stay relative to the site, as they are
    /// documented, and are prefixed here.
    /// </remarks>
    public string ServiceWorker(string pathBase)
    {
        var basePath = pathBase.TrimEnd('/');
        string Under(string path) =>
            path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal) ? basePath + path : path;

        var sw = _options.CurrentValue.ServiceWorker;
        var version = string.IsNullOrWhiteSpace(sw.Version)
            ? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "v1"
            : sw.Version!;

        var shell = J($"{sw.CachePrefix}-shell-{version}");
        var api = J($"{sw.CachePrefix}-api-{version}");
        // Lowercased here rather than in the worker: the prefixes are known at generation time,
        // so normalising them once is cheaper than normalising them on every fetch.
        var apiPrefix = J(Under(sw.ApiPrefix).ToLowerInvariant());
        var skip = JsonSerializer.Serialize(PwaPathRules.SkipPrefixes(sw.SkipPaths, pathBase));
        var navFallback = J(Under(sw.NavigationFallback));

        // First statement, so the imported code can register its own listeners before ours. The
        // line is part of the worker's bytes, so changing the list makes browsers update it.
        var imports = ValidImportScripts(sw);
        var importLine = imports.Count == 0
            ? string.Empty
            : $"importScripts({string.Join(", ", imports.Select(i => J(Under(i))))});\n";

        // With ContentSync off the worker is byte for byte what it was before the feature existed,
        // so the navigation handler keeps its inline skip check and the sync code is not emitted.
        var sync = sw.ContentSync;
        var skipCheck = sync.Enabled
            ? "  if (isSkipped(path)) return;"
            : "  // \"/umbraco/\" must also skip \"/umbraco\" itself, which serves the backoffice without a redirect.\n"
              + "  if (SKIP.some((p) => path.startsWith(p) || (p.endsWith(\"/\") && path === p.slice(0, -1)))) return;";
        var trackNote = sync.Enabled
            ? "// Mirrors TrackInstalls. With tracking off no install record is written to the meta cache. The\n"
              + "// content sync mark is written either way: it is a time the server chose, not visitor data."
            : "// Mirrors TrackInstalls. With tracking off nothing is written to the meta cache.";
        // Only a configured or chosen fallback gets its assets precached, so a site on the default
        // "/" keeps its asset precache off.
        var contentPage = sw.NavigationFallbackUpdated is not null;
        var precacheAssets = sw.PrecacheFallbackAssets
            || contentPage
            || !string.Equals(sw.NavigationFallback, "/", StringComparison.Ordinal);
        var readHtml = precacheAssets ? "const copy = resp.clone();\n        " : string.Empty;
        var putFallback = precacheAssets
            ? "await caches.open(SHELL).then((c) => c.put(NAV_FALLBACK, repaired));\n        "
              + (contentPage ? "await settleFallback(false).catch(() => {});\n        " : string.Empty)
              + "await precacheFallbackAssets(copy);"
            : "return caches.open(SHELL).then((c) => c.put(NAV_FALLBACK, repaired));";
        var assetFns = precacheAssets ? FallbackAssetScript(J(Under("/umbraco/"))) : string.Empty;

        // Present only for a chosen content page. The revision is a keyed hash, so someone reading the
        // worker can learn that the page changed and nothing else: without the secret the date cannot
        // be recovered or checked. The first rebuild after a change and the delayed one carry different
        // values, so a browser that installed in between installs again.
        var revLine = string.Empty;
        var refusal = "if (!cacheable(resp)) return;";
        var settleFns = string.Empty;
        // A worker with no content page forgets the record once it has acted on it. One with a page
        // keeps it: settleFallback rewrites it after a good fetch, and a failed fetch must not lose it.
        var forgetKey = contentPage
            ? string.Empty
            : "    if (last) await meta.delete(FALLBACK_URL_KEY);\n";
        if (sw.NavigationFallbackUpdated is { } updated)
        {
            var rev = "0000000000";
            if (!string.IsNullOrEmpty(sw.NavigationFallbackSecret))
            {
                var message = updated.Ticks.ToString(CultureInfo.InvariantCulture)
                    + (sw.NavigationFallbackSettled ? string.Empty : ":first");
                rev = Convert.ToHexString(HMACSHA256.HashData(
                    Encoding.UTF8.GetBytes(sw.NavigationFallbackSecret), Encoding.UTF8.GetBytes(message)))
                    .ToLowerInvariant()[..10];
            }

            revLine = $"const NAV_FALLBACK_REV = \"{rev}\";\n";
            // A protected page answers an anonymous fetch with a redirect to the sign-in page, whose
            // HTML must not become the offline page. A slash or case change of the same path is not that.
            refusal = "if (!cacheable(resp) || !samePath(new URL(resp.url).pathname, new URL(NAV_FALLBACK, self.location.origin).pathname)) {\n          return settleFallback(true).catch(() => {});\n        }";
            settleFns = FallbackSettleScript;
        }

        var meta = J($"{sw.CachePrefix}-meta");
        var countOn = _options.CurrentValue.TrackInstalls && _options.CurrentValue.TrackOfflineUse ? "true" : "false";

        var text = $$"""
{{importLine}}// Generated by BaryoDev.Umbraco.Pwa. Configured under BaryoDev:Pwa, not edited here.
const SHELL_VERSION = "";
const SHELL = {{shell}};
// Holds the activation time and, with TrackOfflineUse on, the month's two counters. Kept out of the
// stale-cache cleanup so it survives restarts.
const META = {{meta}};
{{trackNote}}
const TRACK = {{(_options.CurrentValue.TrackInstalls ? "true" : "false")}};
// Mirrors TrackInstalls and TrackOfflineUse. Off, nothing is counted, stored or answered.
const COUNT = {{countOn}};
const META_KEY = new URL("/__baryodev-pwa-shell", self.location.origin).href;
const USE_KEY = new URL("/__baryodev-pwa-use", self.location.origin).href;
const API = {{api}};
const API_PREFIX = {{apiPrefix}};
const SKIP = {{skip}};
const NAV_FALLBACK = {{navFallback}};
{{revLine}}const FALLBACK_FETCH_MS = 5000;
// The most entries a runtime cache keeps. The oldest written are evicted first. The navigation
// fallback is never evicted.
const MAX_ENTRIES = 200;

self.addEventListener("install", (event) => {
  // A visitor whose first offline navigation is to a page they have not opened before has
  // nothing cached under that URL, so the fallback is all that stands between them and the
  // browser's own error page. It has to be here rather than fetched on demand.
  //
  // Fetched and put rather than addAll. addAll stores whatever it is handed, so it would have
  // been the one write in this worker that ignores what the server said, and it keeps the
  // redirect flag: a redirected response cannot be replayed for a navigation, which is the
  // failure this precache exists to prevent.
  event.waitUntil(dropOldFallback());
  event.waitUntil(
    // "reload" so the HTTP cache cannot answer with the copy a previous install saw.
    fetch(NAV_FALLBACK, { cache: "reload", signal: typeof AbortSignal !== "undefined" && AbortSignal.timeout ? AbortSignal.timeout(FALLBACK_FETCH_MS) : undefined })
      .then(async (resp) => {
        {{refusal}}

        // A redirected response cannot be replayed for a navigation under the source URL. Keep
        // that safety rule, but cache an equivalent response whose body and metadata came from the
        // final target, without the redirect flag.
        {{readHtml}}let repaired = resp;
        if (resp.redirected) {
          const headers = new Headers(resp.headers);
          // Fetch exposes the decoded body, so these wire-level headers would describe bytes that
          // are no longer in the reconstructed response and can make Cache.put reject it.
          headers.delete("Content-Encoding");
          headers.delete("Content-Length");
          repaired = new Response(await resp.arrayBuffer(), {
            status: resp.status,
            statusText: resp.statusText,
            headers,
          });
        }
        {{putFallback}}
      })
      // A fallback that will not fetch today must not leave the site with no service worker.
      .catch(() => {})
      .then(() => self.skipWaiting()),
  );
});

// The Cache Storage API stores whatever it is handed and enforces no HTTP semantics of its own,
// so every rule the browser's own cache would apply has to be applied here instead.
function cacheable(resp) {
  // 200 only. A 206 partial response (media range requests) is "ok" but Cache Storage refuses it.
  if (resp.status !== 200 || resp.type !== "basic") return false;

  const directives = (resp.headers.get("Cache-Control") || "").toLowerCase().split(",");
  return !directives.some((d) => d.trim() === "no-store" || d.trim() === "private");
}

// Writes to a runtime cache, then evicts the oldest entries beyond MAX_ENTRIES. Cache keys come
// back in insertion order. The offline fallback is skipped so trimming cannot remove it.
function putBounded(name, req, resp) {
  return caches.open(name).then((c) =>
    c.put(req, resp).then(() =>
      c.keys().then((keys) => {
        const fallback = new URL(NAV_FALLBACK, self.location.origin).href;
        const evictable = keys.filter((k) => k.url !== fallback);
        return Promise.all(evictable.slice(0, Math.max(0, keys.length - MAX_ENTRIES)).map((k) => c.delete(k)));
      }),
    ),
  );
}

function storable(resp) {
  // A response that varies on the cookie is per-visitor, so it is not written to a runtime cache.
  // Not applied to the install-time fallback precache, which uses cacheable() alone. Set-Cookie
  // itself is a forbidden response-header name and cannot be read here.
  const vary = (resp.headers.get("Vary") || "").toLowerCase().split(",");
  if (vary.some((v) => v.trim() === "cookie" || v.trim() === "*")) return false;

  // Serving a redirected response from the cache under the original URL hands back the target's
  // body for the source address, and a navigation rejects it outright.
  return cacheable(resp) && !resp.redirected;
}

// A content page recorded in META that is no longer the fallback leaves no copy behind.
const FALLBACK_URL_KEY = new URL("/__baryodev-pwa-fallback", self.location.origin).href;
async function dropOldFallback() {
  try {
    const meta = await caches.open(META);
    const last = await meta.match(FALLBACK_URL_KEY);
    const previous = last ? await last.text() : "";
    if (previous && previous !== new URL(NAV_FALLBACK, self.location.origin).href) await caches.open(SHELL).then((c) => c.delete(previous, { ignoreVary: true }));
{{forgetKey}}  } catch (e) {}
}

{{settleFns}}{{assetFns}}self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches
      .keys()
      .then((keys) =>
        Promise.all(keys.filter((k) => k !== SHELL && k !== API && k !== META).map((k) => caches.delete(k))),
      )
      .then(() => (TRACK ? recordActivation() : undefined))
      .then(() => (COUNT ? undefined : forgetUsage()))
      .then(() => self.clients.claim()),
  );
});

// Best effort: a failed write leaves the activation time unknown, never the worker broken.
function recordActivation() {
  const entry = JSON.stringify({ shellVersion: SHELL_VERSION, shellUpdatedAt: new Date().toISOString() });
  return caches
    .open(META)
    .then((c) => c.put(META_KEY, new Response(entry, { headers: { "Content-Type": "application/json" } })))
    .catch(() => {});
}

// With counting off, a record left by an earlier build that had it on is removed. The meta cache
// is not opened if it does not exist.
function forgetUsage() {
  return caches
    .has(META)
    .then((has) => (has ? caches.open(META).then((c) => c.delete(USE_KEY)) : undefined))
    .catch(() => {});
}

function readActivation() {
  return caches
    .open(META)
    .then((c) => c.match(META_KEY))
    .then((r) => (r ? r.json() : null))
    .then((m) => (m && m.shellVersion === SHELL_VERSION ? m.shellUpdatedAt : null))
    .catch(() => null);
}

// Offline use: two counters for the current UTC month, held in memory and written to the meta cache
// at most one write every two seconds. Nothing but the month and the two numbers is ever kept.
const FLUSH_MS = 2000;
const MAX_COUNT = 10000000;
let usage = null;
let usageLoad = null;
let flushTimer = null;

function monthNow() {
  return new Date().toISOString().slice(0, 7);
}

// A new month starts again at zero.
function currentUsage() {
  const month = monthNow();
  if (!usage || usage.month !== month) usage = { month, offlineLaunches: 0, cacheServed: 0 };
  return usage;
}

function isCount(v) {
  return Number.isInteger(v) && v >= 0;
}

// Folds the stored counters into the ones counted since the worker started, once.
function loadUsage() {
  if (!usageLoad) {
    currentUsage();
    usageLoad = caches
      .open(META)
      .then((c) => c.match(USE_KEY))
      // A record that is present but unreadable counts as no record.
      .then((r) => (r ? r.json().catch(() => null) : null))
      .then((rec) => {
        const u = currentUsage();
        if (rec && rec.month === u.month && isCount(rec.offlineLaunches) && isCount(rec.cacheServed)) {
          u.offlineLaunches = Math.min(MAX_COUNT, u.offlineLaunches + rec.offlineLaunches);
          u.cacheServed = Math.min(MAX_COUNT, u.cacheServed + rec.cacheServed);
        }
        return true;
      })
      // A failed read must not let the next flush overwrite stored counts with memory-only ones.
      .catch(() => {
        usageLoad = null;
        return false;
      });
  }
  return usageLoad;
}

function flushUsage() {
  flushTimer = null;
  return loadUsage()
    .then((loaded) => {
      if (!loaded) return;
      const u = currentUsage();
      const entry = JSON.stringify({ month: u.month, offlineLaunches: u.offlineLaunches, cacheServed: u.cacheServed });
      return caches
        .open(META)
        .then((c) => c.put(USE_KEY, new Response(entry, { headers: { "Content-Type": "application/json" } })));
    })
    .catch(() => {});
}

// Called with no request data at all: an answer came from the cache, and it was or was not a
// navigation that the network failed to answer.
function countUse(offlineNavigation) {
  if (!COUNT) return;
  loadUsage();
  const u = currentUsage();
  u.cacheServed = Math.min(MAX_COUNT, u.cacheServed + 1);
  if (offlineNavigation) u.offlineLaunches = Math.min(MAX_COUNT, u.offlineLaunches + 1);
  if (!flushTimer) flushTimer = setTimeout(flushUsage, FLUSH_MS);
}

// Passes a cache lookup through, counting it when something was found.
function counted(offlineNavigation) {
  return (found) => {
    if (found) countUse(offlineNavigation);
    return found;
  };
}

self.addEventListener("message", (event) => {
  if (event.data === "clear-api-cache") event.waitUntil(caches.delete(API));

  if (event.data && event.data.type === "shell-version" && event.ports && event.ports[0]) {
    const port = event.ports[0];
    event.waitUntil(
      Promise.all([readActivation(), COUNT ? loadUsage() : null]).then(([at]) => {
        const answer = { shellVersion: SHELL_VERSION };
        if (at) answer.shellUpdatedAt = at;
        if (COUNT) {
          const u = currentUsage();
          answer.offlineMonth = u.month;
          answer.offlineLaunches = u.offlineLaunches;
          answer.cacheServed = u.cacheServed;
        }
        port.postMessage(answer);
      }),
    );
  }
});

// ASP.NET routing matches paths case-insensitively and decodes percent-escapes before it routes.
// URL.pathname does neither, so /Umbraco/, /UMBRACO/ and /%75mbraco/ all reach the backoffice while
// a raw startsWith against "/umbraco/" misses every one of them. Every path comparison in this file
// goes through here, so a new one cannot reintroduce the gap by forgetting to normalise.
function normalisePath(pathname) {
  let p = pathname;
  try {
    p = decodeURIComponent(p);
  } catch (e) {
    // A malformed escape such as /%zz is not decodable. Comparing the raw form is the safe
    // fallback: it can only fail to match, and an unmatched path is simply left uncached.
  }
  return p.toLowerCase();
}

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") return;

  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;

  const path = normalisePath(url.pathname);
{{skipCheck}}

  // Live data: fresh when online, cached copy only as an offline fallback.
  if (path.startsWith(API_PREFIX)) {
    event.respondWith(
      fetch(req)
        .then((resp) => {
          if (storable(resp)) {
            const copy = resp.clone();
            putBounded(API, req, copy).catch(() => {});
          }
          return resp;
        })
        .catch(() =>
          caches.match(req).then(counted(false)).then(
            (cached) =>
              cached ||
              new Response(JSON.stringify({ offline: true }), {
                status: 503,
                headers: { "Content-Type": "application/json" },
              }),
          ),
        ),
    );
    return;
  }

  if (req.mode === "navigate") {
    event.respondWith(
      fetch(req)
        .then((resp) => {
          if (storable(resp)) {
            const copy = resp.clone();
            putBounded(SHELL, req, copy).catch(() => {});
          }
          return resp;
        })
        .catch(() =>
          caches
            .match(req)
            .then((r) => r || caches.match(NAV_FALLBACK))
            .then(counted(true)),
        ),
    );
    return;
  }

  // Plain assets: stale-while-revalidate. A cached copy answers at once and the network refreshes
  // it in the background, so a changed asset is current by the next request. Cache-first would be
  // faster, but it is only safe for fingerprinted URLs, and the package cannot know whether a site
  // fingerprints its assets, so a cached copy is never trusted to stay valid forever.
  // A conditional request, so an unchanged file costs a 304 rather than a second download, and a
  // fresh entry in the browser's HTTP cache does not hide a change on the server.
  const refresh = fetch(req, { cache: "no-cache" }).then((resp) => {
    if (!storable(resp)) return resp;
    const copy = resp.clone();
    // The write is best-effort. A refused put (quota, an unexpected status) must never turn a
    // response that arrived into a failed request.
    return putBounded(SHELL, req, copy)
      .catch(() => {})
      .then(() => resp);
  });
  // The refresh outlives the response when a cached copy answers, so the worker must not be
  // stopped before it lands. Offline it fails quietly; the cached copy already answered.
  event.waitUntil(refresh.catch(() => {}));
  // A cached answer counts only when the refresh fails to reach the origin. A resolved response,
  // whatever its status, means the origin was reached.
  event.respondWith(
    caches.match(req).then((cached) => {
      if (cached) refresh.catch(() => countUse(false));
      return cached || refresh;
    }),
  );
});
""";

        if (sync.Enabled) text += ContentSyncWorker(Under("/umbraco/pwa/api/changes"), Math.Clamp(sync.MaxPages, 1, 50));

        // Appended only with FormSync on, so a worker without it is byte for byte what it was and
        // never opens the forms database.
        if (_options.CurrentValue.FormSync.Enabled)
        {
            text += FormsWorker(Under(FormsSyncPath), FormsMaxAgeMs(_options.CurrentValue.FormSync));
        }

        // The hash covers every byte of the worker except the value being computed, so any change
        // to the generated text, including configuration baked into it, gives a new version.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..10];
        return text.Replace(ShellVersionLine, $"const SHELL_VERSION = \"{hash}\";", StringComparison.Ordinal);
    }

    // Appended only with ContentSync on, so a worker without it is byte for byte what it was.
    private static string ContentSyncWorker(string changesUrl, int maxPages) => $$"""


// Content sync. A periodic sync asks which pages changed and caches them the way a navigation
// would have: no credentials, the same storable and cacheable rules, the same cache and key shape.
const SYNC_TAG = {{J(ContentSyncTag)}};
const SYNC_URL = {{J(changesUrl)}};
const SYNC_MAX_PAGES = {{maxPages.ToString(CultureInfo.InvariantCulture)}};
const SYNC_PAGE_BYTES = 1048576;
const SYNC_RUN_BYTES = 4194304;
const SYNC_URL_CHARS = 2000;
const SYNC_LIST_BYTES = 65536;
const SYNC_FETCH_MS = 10000;
const SYNC_BATCH_MS = 7 * 24 * 60 * 60 * 1000;
const SYNC_KEY = new URL("/__baryodev-pwa-sync", self.location.origin).href;
// What a navigation sends, so a cached page is found by one whose Vary names Accept.
const SYNC_ACCEPT =
  "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7";

// The one copy of the rule that keeps a path out of the cache, used by navigations and by sync.
function isSkipped(path) {
  // "/umbraco/" must also skip "/umbraco" itself, which serves the backoffice without a redirect.
  return SKIP.some((p) => path.startsWith(p) || (p.endsWith("/") && path === p.slice(0, -1)));
}

self.addEventListener("periodicsync", (e) => {
  if (e.tag === SYNC_TAG) e.waitUntil(sync());
});

function validMark(m) {
  return typeof m === "string" && m.length > 0 && m.length < 200;
}

function readMark() {
  return caches
    .open(META)
    .then((c) => c.match(SYNC_KEY))
    .then((r) => (r ? r.json() : null))
    .then((m) => {
      if (!m || !validMark(m.mark)) return null;
      const ok =
        validMark(m.target) &&
        typeof m.started === "number" &&
        isFinite(m.started) &&
        Array.isArray(m.pending) &&
        m.pending.length > 0 &&
        m.pending.length <= SYNC_MAX_PAGES &&
        m.pending.every((d) => typeof d === "string" && d.length <= SYNC_URL_CHARS);
      return { mark: m.mark, target: ok ? m.target : null, pending: ok ? m.pending : null, started: ok ? m.started : 0 };
    })
    .catch(() => null);
}

function writeMark(record) {
  return caches
    .open(META)
    .then((c) => c.put(SYNC_KEY, new Response(JSON.stringify(record), { headers: { "Content-Type": "application/json" } })))
    .catch(() => {});
}

// Settled means cached or never cacheable. Anything transient is unsettled and keeps the old mark,
// and the pages not yet settled are kept as a pending batch for the next run.
const SYNC_SETTLED = 0;
const SYNC_RETRY = 1;
const SYNC_STOP = 2;

function syncSignal() {
  return typeof AbortSignal !== "undefined" && AbortSignal.timeout ? AbortSignal.timeout(SYNC_FETCH_MS) : undefined;
}

// Resolves a Blob, or null once the body is known to exceed cap. Stops reading as soon as it does.
async function readCapped(resp, cap) {
  if (Number(resp.headers.get("Content-Length")) > cap) return null;
  if (!resp.body || typeof resp.body.getReader !== "function") {
    const whole = await resp.blob();
    return whole.size > cap ? null : whole;
  }
  const reader = resp.body.getReader();
  const chunks = [];
  let total = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > cap) {
      reader.cancel().catch(() => {});
      return null;
    }
    chunks.push(value);
  }
  return new Blob(chunks);
}

async function syncPage(u, run) {
  if (typeof u !== "string" || u.length > SYNC_URL_CHARS || !u.startsWith("/") || u.startsWith("//")) return SYNC_SETTLED;
  const url = new URL(u, self.location.origin);
  if (url.origin !== self.location.origin) return SYNC_SETTLED;

  const path = normalisePath(url.pathname);
  if (isSkipped(path) || path.startsWith(API_PREFIX)) return SYNC_SETTLED;

  const remaining = SYNC_RUN_BYTES - run.bytes;
  if (remaining <= 0) return SYNC_STOP;

  // Omitted credentials, so a signed-in member's variant of a page is never what gets cached.
  // No-store, so the HTTP cache cannot answer with a body from before a republish.
  const req = new Request(url.href, { credentials: "omit", cache: "no-store", headers: { Accept: SYNC_ACCEPT } });
  let blob;
  let resp;
  try {
    resp = await fetch(req, { signal: syncSignal() });
    if (resp.status >= 500 || resp.status === 408 || resp.status === 425 || resp.status === 429) return SYNC_RETRY;
    if (!storable(resp)) return SYNC_SETTLED;
    const length = resp.headers.get("Content-Length");
    // Over the page limit will never fit, so it is settled. Within it but over what is left of the
    // run, the run stops and the page stays pending.
    if (length !== null && Number(length) > SYNC_PAGE_BYTES) return SYNC_SETTLED;
    if (length !== null && Number(length) > remaining) return SYNC_STOP;
    blob = await readCapped(resp, Math.min(SYNC_PAGE_BYTES, remaining));
  } catch (e) {
    return SYNC_RETRY;
  }
  if (!blob) return remaining < SYNC_PAGE_BYTES ? SYNC_STOP : SYNC_SETTLED;

  // Fetch exposes the decoded body, so these headers would describe bytes that are not stored.
  const headers = new Headers(resp.headers);
  headers.delete("Content-Encoding");
  headers.delete("Content-Length");
  try {
    await putBounded(SHELL, req, new Response(blob, { status: resp.status, statusText: resp.statusText, headers }));
    run.bytes += blob.size;
  } catch (e) {
    // A refused write is not worth holding the mark back for.
  }
  return SYNC_SETTLED;
}

// Returns the URLs that did not settle, in order. Once the run stops, the rest are left unsettled.
async function syncUrls(urls, run) {
  const left = [];
  let stopped = false;
  for (const u of urls) {
    if (stopped) {
      left.push(u);
      continue;
    }
    const outcome = await syncPage(u, run);
    if (outcome === SYNC_SETTLED) continue;
    left.push(u);
    if (outcome === SYNC_STOP) stopped = true;
  }
  return left;
}

async function sync() {
  try {
    let stored = await readMark();
    const run = { bytes: 0 };

    if (stored && stored.pending && Date.now() - stored.started > SYNC_BATCH_MS) {
      // A page that keeps failing must not pin the worker, so an old batch is dropped.
      stored = { mark: stored.target, target: null, pending: null, started: 0 };
      await writeMark({ mark: stored.mark });
    }

    // The endpoint is not asked while a batch is pending. A page republished meanwhile has a publish
    // time after target, so the request after target lists it again and it is fetched anew.
    if (stored && stored.pending) {
      const left = await syncUrls(stored.pending, run);
      if (left.length === 0) await writeMark({ mark: stored.target });
      else await writeMark({ mark: stored.mark, target: stored.target, pending: left, started: stored.started });
      return;
    }

    const resp = await fetch(SYNC_URL + (stored ? "?since=" + encodeURIComponent(stored.mark): ""), {
      credentials: "omit",
      cache: "no-store",
      signal: syncSignal(),
    });
    if (resp.status !== 200) return;

    const raw = await readCapped(resp, SYNC_LIST_BYTES);
    if (!raw) return;
    const body = JSON.parse(await raw.text());
    if (!body || !validMark(body.mark) || !Array.isArray(body.urls)) return;

    const left = await syncUrls(body.urls.slice(0, SYNC_MAX_PAGES), run);
    // A list longer than this worker's cap leaves a tail it never sees, so it is not trusted:
    // no new mark and no batch, and the next run asks again.
    if (body.urls.length > SYNC_MAX_PAGES) return;
    if (left.length === 0) await writeMark({ mark: body.mark });
    else if (stored) await writeMark({ mark: stored.mark, target: body.mark, pending: left, started: Date.now() });
  } catch (e) {
    // Nothing is stored, so the next run starts from the same mark.
  }
}
""";

    // A refused answer drops the copy kept under the current URL, so a page that became protected or
    // unpublished is not served offline from an old one. A fetch that failed never gets here. The URL
    // last stored is kept in the meta cache so a changed fallback URL leaves no old entry behind.
    private const string FallbackSettleScript = """
function samePath(a, b) {
  const norm = (p) => {
    const lower = p.toLowerCase();
    return lower.length > 1 && lower.endsWith("/") ? lower.slice(0, -1) : lower;
  };
  return norm(a) === norm(b);
}

async function settleFallback(refused) {
  const shell = await caches.open(SHELL);
  const meta = await caches.open(META);
  const current = new URL(NAV_FALLBACK, self.location.origin).href;
  const last = await meta.match(FALLBACK_URL_KEY);
  const previous = last ? await last.text() : "";
  if (previous && previous !== current) await shell.delete(previous, { ignoreVary: true });
  if (refused) await shell.delete(current, { ignoreVary: true });
  await meta.put(FALLBACK_URL_KEY, new Response(current));
}

""";

    private static string FallbackAssetScript(string backoffice) => $$"""
// The fallback page is useless offline if it renders unstyled, so the stylesheets, scripts and images
// it names are stored with it. Found with a tolerant pattern because a worker has no DOM. Same origin
// only, capped, and never the backoffice or anything the worker skips. Each goes through storable()
// and putBounded() like any other write, and a failure is ignored so install never depends on one.
const FALLBACK_ASSET_LIMIT = 30;
const FALLBACK_ASSET_HTML = 200000;
const FALLBACK_ASSET_FETCH_MS = 5000;
const FALLBACK_ASSET_TOTAL_MS = 8000;
const BACKOFFICE = {{backoffice}}.toLowerCase();

function tagAttribute(attributes, name) {
  const m = new RegExp("(?:^|\\s)" + name + "\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'>]+))", "i").exec(attributes);
  return m ? (m[1] !== undefined ? m[1] : m[2] !== undefined ? m[2] : m[3]) : null;
}

function fallbackAssetUrls(html) {
  const base = new URL(NAV_FALLBACK, self.location.origin);
  const found = [];
  const text = html.slice(0, FALLBACK_ASSET_HTML);
  const tags = /<(link|script|img)\b([^>]{0,2000})>/gi;
  let tag;
  while (found.length < FALLBACK_ASSET_LIMIT && (tag = tags.exec(text)) !== null) {
    const name = tag[1].toLowerCase();
    if (name === "link" && !/(?:^|\s)rel\s*=\s*["']?[^"'>]*\bstylesheet\b/i.test(tag[2])) continue;
    const raw = tagAttribute(tag[2], name === "link" ? "href" : "src");
    if (!raw) continue;

    let url;
    try {
      url = new URL(raw.replace(/&amp;/g, "&"), base);
    } catch (e) {
      continue;
    }
    if (url.origin !== self.location.origin) continue;

    const path = normalisePath(url.pathname);
    const skipped = SKIP.concat([BACKOFFICE, API_PREFIX]).some((p) => path.startsWith(p) || (p.endsWith("/") && path === p.slice(0, -1)));
    url.hash = "";
    if (skipped || url.href === base.href || found.includes(url.href)) continue;
    found.push(url.href);
  }
  return found;
}

// The fallback itself is already stored when this runs, so nothing here can lose it. Reading and
// parsing sit inside the same bound as the fetches, so install is held for FALLBACK_ASSET_TOTAL_MS
// at most.
async function precacheFallbackAssets(copy) {
  const work = (async () => {
    const html = await copy.text();
    await Promise.all(
      fallbackAssetUrls(html).map((href) =>
        fetch(href, { cache: "reload", signal: typeof AbortSignal !== "undefined" && AbortSignal.timeout ? AbortSignal.timeout(FALLBACK_ASSET_FETCH_MS) : undefined })
          .then((resp) => (storable(resp) ? putBounded(SHELL, new Request(href), resp) : undefined))
          .catch(() => {}),
      ),
    );
  })().catch(() => {});
  let timer;
  const limit = new Promise((resolve) => { timer = setTimeout(resolve, FALLBACK_ASSET_TOTAL_MS); });
  await Promise.race([work, limit]);
  clearTimeout(timer);
}


""";

    private const string FormsSyncPath = "/umbraco/pwa/api/forms-sync";

    private static string FormsMaxAgeMs(PwaFormSyncOptions sync) =>
        ((long)PwaFormSyncLimits.MaxAge(sync).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    private static string FormsWorker(string submitUrl, string maxAgeMs) => $$"""


// Forms queue. A one-off sync replays what visitors saved while offline. Items live in IndexedDB on
// the device and nothing is sent anywhere until the visitor is back online.
const FQ_MAX_AGE = {{maxAgeMs}};
const FQ_TOKEN_URL = {{J(submitUrl + "/token?form=")}};
const FQ_SUBMIT_URL = {{J(submitUrl)}};
{{FormsCore}}
// After a settlement is committed, open pages are told so they can refresh what they show.
fqAnnounce = function () {
  self.clients.matchAll({ type: "window", includeUncontrolled: true }).then(function (list) {
    list.forEach(function (c) { c.postMessage({ type: "pwa-forms-settled" }); });
  }).catch(function () {});
};

self.addEventListener("sync", (event) => {
  if (event.tag === FQ_TAG) event.waitUntil(fqReplay());
});

self.addEventListener("activate", (event) => {
  event.waitUntil(fqSweep().catch(() => {}));
});
""";

    /// <summary>The one line the client carries with the queue off. It removes what an earlier configuration saved.</summary>
    internal const string FormsOffClient =
        "  if (\"indexedDB\" in window) try { indexedDB.deleteDatabase(\"pwa-forms\") } catch (e) {}\n";

    private static string FormsClient(PwaFormSyncOptions sync)
    {
        var ids = sync.FormIds
            .Where(i => !string.IsNullOrWhiteSpace(i) && i.Length <= 200)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return $$"""
  // Forms queue. Only on eligible forms, and only when the browser reports no connection at submit
  // time. The saved values stay on this device until the site accepts or refuses them.
  var FQ_FORMS = {{JsonSerializer.Serialize(ids)}};
  var FQ_MAX_AGE = {{FormsMaxAgeMs(sync)}};
  var FQ_TOKEN_URL = BASE + "{{FormsSyncPath}}/token?form=";
  var FQ_SUBMIT_URL = BASE + "{{FormsSyncPath}}";
{{FormsCore}}{{FormsPage}}
""";
    }

    // Shared by the worker and the page. The page runs it when the browser has no SyncManager, so it
    // uses only what both have: indexedDB, fetch and promises.
    private const string FormsCore = """
var FQ_TAG = "pwa-forms";
var FQ_DB = "pwa-forms";
var FQ_STORE = "items";
var FQ_REASON = {
  expired: "It was saved too long ago to be sent.",
  aged: "This message expired before it could be sent.",
  unconfirmed: "We could not confirm your message arrived. Check before sending it again.",
  gone: "This form can no longer be sent from this device.",
  failed: "The site could not take it. Please send it again.",
  rejected: "The site did not accept it.",
  other: "It could not be sent."
};
var FQ_LEASE_MS = 60000;
var FQ_PURGE_EXTRA = 86400000;

function fqOpen() {
  return new Promise(function (resolve, reject) {
    var req = indexedDB.open(FQ_DB, 1);
    req.onupgradeneeded = function () { req.result.createObjectStore(FQ_STORE, { keyPath: "id" }); };
    req.onsuccess = function () { resolve(req.result); };
    req.onerror = function () { reject(req.error); };
    req.onblocked = function () { reject(new Error("blocked")); };
  });
}

function fqRun(mode, work) {
  return fqOpen().then(function (db) {
    return new Promise(function (resolve, reject) {
      var tx = db.transaction(FQ_STORE, mode);
      var req = work(tx.objectStore(FQ_STORE));
      tx.oncomplete = function () { db.close(); resolve(req.result); };
      tx.onabort = tx.onerror = function () { db.close(); reject(tx.error); };
    });
  });
}

function fqAll() {
  return fqRun("readonly", function (s) { return s.getAll(); }).then(function (list) { return list || []; });
}

function fqPut(item) {
  return fqRun("readwrite", function (s) { return s.put(item); });
}

function fqId() {
  if (typeof crypto !== "undefined" && crypto.randomUUID) return crypto.randomUUID();
  return Date.now().toString(36) + Math.random().toString(36).slice(2);
}

function fqDelete(id) {
  return fqRun("readwrite", function (s) { return s.delete(id); });
}

// One transaction, so a replay cannot interleave with it. A pending item past the age limit is not
// deleted but failed with its values kept, so the visitor learns it was never sent. Failed and sent
// items are deleted a day after they settled.
function fqSweep() {
  var aged = Date.now() - FQ_MAX_AGE;
  var purge = Date.now() - FQ_PURGE_EXTRA;
  return fqRun("readwrite", function (s) {
    var all = s.getAll();
    all.onsuccess = function () {
      (all.result || []).forEach(function (i) {
        if (i.state === "pending") {
          if (!(i.createdAt > aged)) {
            i.state = "failed";
            i.token = null;
            i.leaseUntil = 0;
            i.leaseOwner = null;
            i.reason = i.attempted ? FQ_REASON.unconfirmed : FQ_REASON.aged;
            i.settledAt = Date.now();
            s.put(i);
          }
        } else if (!((i.settledAt || i.createdAt) > purge)) {
          s.delete(i.id);
        }
      });
    };
    return all;
  });
}

function fqHasLocks() {
  return typeof navigator !== "undefined" && !!navigator.locks && !!navigator.locks.request;
}

// One replay at a time across the worker and every open page.
function fqLocked(job) {
  if (fqHasLocks()) return navigator.locks.request("pwa-forms-replay", job);
  return job();
}

// Without Web Locks a lease on the item stands in for the lock. Each claim has an owner id, and the
// check and the write share one transaction, so two contexts cannot both take it. Resolves the
// stored item, or null when a live lease is held or the item is no longer pending. A token the row
// already holds is kept, so a new owner reuses it instead of fetching another.
function fqClaim(item) {
  if (fqHasLocks()) return Promise.resolve(item);
  var owner = fqId();
  var claimed = null;
  return fqRun("readwrite", function (s) {
    var req = s.get(item.id);
    req.onsuccess = function () {
      var cur = req.result;
      if (!cur || cur.state !== "pending" || cur.leaseUntil > Date.now()) return;
      cur.leaseUntil = Date.now() + FQ_LEASE_MS;
      cur.leaseOwner = owner;
      claimed = cur;
      s.put(cur);
    };
    return req;
  }).then(function () { return claimed; });
}

// Replay writes touch only a row that still exists, so a discard during a replay is not undone, and
// without Web Locks only while the row is still leased to this owner. Resolves "written", "gone" or
// "lost". The gate runs inside the transaction and may change the item before it is stored.
function fqWrite(item, gate, owner) {
  var outcome = "written";
  var who = owner === undefined ? item.leaseOwner : owner;
  return fqRun("readwrite", function (s) {
    var req = s.get(item.id);
    req.onsuccess = function () {
      var cur = req.result;
      if (!cur) { outcome = "gone"; return; }
      if (who && cur.leaseOwner !== who) { outcome = "lost"; return; }
      if (gate) {
        var g = gate();
        if (g) outcome = g;
      }
      s.put(item);
    };
    return req;
  }).then(function () { return outcome; });
}

function fqLost() {
  var err = new Error("lease lost");
  err.fqLost = true;
  return err;
}

function fqRelease(item) {
  if (!item.leaseUntil) return Promise.resolve();
  var owner = item.leaseOwner;
  item.leaseUntil = 0;
  item.leaseOwner = null;
  return fqWrite(item, null, owner).catch(function () {});
}

// Set by the worker, which tells its open pages that something settled.
var fqAnnounce = null;

function fqSettleFields(item, state, reason, errors) {
  item.state = state;
  item.token = null;
  item.leaseUntil = 0;
  item.leaseOwner = null;
  item.settledAt = Date.now();
  if (state === "sent") item.values = {};
  if (reason) item.reason = reason;
  if (errors) item.errors = errors;
}

// A sent item keeps nothing the visitor typed. A failed one keeps its values so the form can be filled in again.
function fqMark(item, state, reason, errors) {
  var owner = item.leaseOwner;
  fqSettleFields(item, state, reason, errors);
  return fqWrite(item, null, owner).then(function (outcome) {
    if (outcome === "written" && fqAnnounce) fqAnnounce();
    return outcome;
  });
}

// Resolves a token, or null when the form is no longer listed. Rejects on anything worth retrying.
function fqFetchToken(formId) {
  return fetch(FQ_TOKEN_URL + encodeURIComponent(formId), { credentials: "same-origin", cache: "no-store" }).then(function (r) {
    if (r.status === 404) return null;
    if (r.status !== 200) throw new Error("token " + r.status);
    return r.json().then(function (b) {
      if (!b || typeof b.token !== "string") throw new Error("token body");
      return b.token;
    });
  });
}

// 429 and 5xx throw, which stops the run and leaves the item pending. A 502 is terminal only with the
// endpoint's own failed answer, which means the server claimed the token before the handler failed.
// A gateway's 502 says nothing about that, so it is retried. A 200
// that is not our own answer (a captive portal, a proxy page) is not an answer: the token was not
// claimed, so a later retry is safe. A duplicate for an item tried before this run may be that
// earlier try arriving or someone else's claim, so it is never reported as sent.
function fqSettle(item, status, body, wasAttempted) {
  if (status === 200) {
    if (body.status === "accepted") return fqMark(item, "sent");
    if (body.status === "duplicate") {
      return wasAttempted ? fqMark(item, "failed", FQ_REASON.unconfirmed) : fqMark(item, "sent");
    }
    throw new Error("retry later");
  }
  if (status === 422) {
    if (body.status === "invalid" && body.errors && typeof body.errors === "object") return fqMark(item, "failed", "", body.errors);
    return fqMark(item, "failed", typeof body.reason === "string" && body.reason ? body.reason : FQ_REASON.rejected);
  }
  // An item already sent once may have been saved before its answer was lost, so it is unconfirmed.
  if (status === 400 && body.status === "expired") return fqMark(item, "failed", wasAttempted ? FQ_REASON.unconfirmed : FQ_REASON.expired);
  if (status === 404) return fqMark(item, "failed", FQ_REASON.gone);
  if (status === 502 && body.status === "failed") return fqMark(item, "failed", FQ_REASON.failed);
  if (status === 400 || status === 403 || status === 415) return fqMark(item, "failed", FQ_REASON.other);
  throw new Error("retry later");
}

// The token and attempted: true are written together before the post, so a crash or an aborted
// request cannot leave a claimed token that the item does not know about. The age is checked in
// that same transaction, after the token is in hand. A token the item already held that is expired
// on the first try was never claimed, so it is replaced once.
function fqPost(item, held, wasAttempted, replaced) {
  var ready = item.token ? Promise.resolve(true) : fqFetchToken(item.formId).then(function (token) {
    if (!token) return false;
    item.token = token;
    return true;
  });
  return ready.then(function (ok) {
    if (!ok) return fqMark(item, "failed", FQ_REASON.gone);
    var expired = false;
    item.attempted = true;
    return fqWrite(item, function () {
      if (item.createdAt > Date.now() - FQ_MAX_AGE) return null;
      expired = true;
      fqSettleFields(item, "failed", wasAttempted ? FQ_REASON.unconfirmed : FQ_REASON.aged);
      item.attempted = wasAttempted;
      return "aged";
    }).then(function (outcome) {
      if (outcome === "lost") throw fqLost();
      if (expired && fqAnnounce) fqAnnounce();
      if (outcome === "gone" || expired) return null;
      return fetch(FQ_SUBMIT_URL, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        credentials: "same-origin",
        cache: "no-store",
        body: JSON.stringify({ token: item.token, values: item.values })
      }).then(function (r) {
        return r.json().catch(function () { return null; }).then(function (parsed) {
          var body = parsed && typeof parsed === "object" ? parsed : {};
          if (r.status === 400 && body.status === "expired" && held && !wasAttempted && !replaced) {
            item.token = null;
            return fqWrite(item).then(function (o) {
              if (o === "lost") throw fqLost();
              if (o === "gone") return null;
              return fqPost(item, false, wasAttempted, true);
            });
          }
          return fqSettle(item, r.status, body, wasAttempted);
        });
      });
    });
  });
}

function fqSend(item) {
  return fqClaim(item).then(function (current) {
    if (!current) return;
    return fqPost(current, !!current.token, current.attempted === true, false).catch(function (err) {
      return fqRelease(current).then(function () {
        if (err && err.fqLost) return;
        throw err;
      });
    });
  });
}

// Oldest first. A rejection stops the run so the browser retries it later.
function fqReplay() {
  return fqLocked(function () {
    return fqSweep().then(fqAll).then(function (items) {
      var pending = items.filter(function (i) { return i.state === "pending"; })
        .sort(function (a, b) { return a.createdAt - b.createdAt; });
      return pending.reduce(function (chain, item) {
        return chain.then(function () { return fqSend(item); });
      }, Promise.resolve());
    });
  });
}

""";

    private const string FormsPage = """
var fqSync = typeof SyncManager !== "undefined" && "serviceWorker" in navigator;
var fqTokens = {};
var fqPrefilled = {};
var fqForms = [];

function fqNothing() {}

function fqIdOf(form) {
  var input = form.querySelector('input[name="FormId"]');
  return input ? input.value : "";
}

// Anything this cannot replay faithfully is never touched: uploads, captchas and multi-step forms.
// A form that asks the browser not to remember it is not saved either.
function fqEligible(form) {
  if (FQ_FORMS.indexOf(fqIdOf(form)) < 0) return false;
  if ((form.getAttribute("autocomplete") || "").toLowerCase() === "off") return false;
  if (form.querySelector('input[type="file"], [data-sitekey], .g-recaptcha, .h-captcha, input[name*="captcha" i], input[name="PreviousClicked"]')) return false;
  // form.elements as well: a control can belong to the form from outside it with form="id".
  var els = form.elements;
  for (var i = 0; i < els.length; i++) {
    var el = els[i];
    var name = el.name || "";
    if ((el.type || "").toLowerCase() === "file") return false;
    if (/captcha/i.test(name) || name === "PreviousClicked") return false;
    if (name === "FormStep" && el.value !== "0") return false;
  }
  return true;
}

// Whether a field must stay off the device: autocomplete="off" on it or any ancestor inside the
// form, and the autocomplete tokens for cards, one time codes and passwords.
function fqPrivate(el, form) {
  for (var n = el; n && n !== form; n = n.parentElement) {
    if ((n.getAttribute("autocomplete") || "").toLowerCase() === "off") return true;
  }
  return (el.getAttribute("autocomplete") || "").toLowerCase().split(/\s+/).some(function (t) {
    return t.indexOf("cc-") === 0 || t === "one-time-code" || t === "new-password" || t === "current-password";
  });
}

// Passwords, private fields and the page's own tokens are never stored.
function fqValues(form, submitter) {
  var skip = Object.create(null);
  Array.prototype.forEach.call(form.elements, function (el) {
    if (el.name && (el.type === "password" || fqPrivate(el, form))) skip[el.name] = true;
  });
  var values = {};
  var data;
  try {
    data = submitter ? new FormData(form, submitter) : new FormData(form);
  } catch (err) {
    data = new FormData(form);
  }
  data.forEach(function (v, name) {
    if (typeof v !== "string" || skip[name] || name.indexOf("__") === 0 || name === "ufprt") return;
    if (!Object.prototype.hasOwnProperty.call(values, name)) values[name] = [];
    values[name].push(v);
  });
  return values;
}

// Checkboxes, radios and selects match by value. Other inputs sharing a name take their values by
// position, in the order they were captured.
function fqPrefill(form, values) {
  var seen = Object.create(null);
  Array.prototype.forEach.call(form.elements, function (el) {
    if (!el.name || !Object.prototype.hasOwnProperty.call(values, el.name) || !Array.isArray(values[el.name])) return;
    var list = values[el.name];
    var type = (el.type || "").toLowerCase();
    if (el.tagName === "SELECT") {
      Array.prototype.forEach.call(el.options, function (o) { o.selected = list.indexOf(o.value) >= 0; });
    } else if (el.tagName !== "INPUT" && el.tagName !== "TEXTAREA") {
      return;
    } else if (type === "checkbox" || type === "radio") {
      el.checked = list.indexOf(el.value) >= 0;
    } else if (["password", "file", "submit", "button", "reset", "image"].indexOf(type) < 0) {
      if (el.disabled) return;
      var at = seen[el.name] || 0;
      seen[el.name] = at + 1;
      if (type !== "hidden") el.value = at < list.length ? String(list[at]) : "";
    }
  });
}

function fqLine(parent, tag, text) {
  var el = document.createElement(tag);
  el.textContent = text;
  parent.appendChild(el);
  return el;
}

function fqNote(form, text) {
  var notes = form.bdFqNotes || (form.bdFqNotes = []);
  if (notes.indexOf(text) < 0) notes.push(text);
}

// Text only ever goes in through textContent: names, messages and reasons are not trusted.
function fqRender(form, items) {
  var el = form.bdFqStatus;
  while (el.firstChild) el.removeChild(el.firstChild);
  (form.bdFqNotes || []).forEach(function (text) { fqLine(el, "p", text); });

  var id = fqIdOf(form);
  items.filter(function (i) { return i.formId === id && (i.state === "pending" || i.state === "failed"); })
    .sort(function (a, b) { return a.createdAt - b.createdAt; })
    .forEach(function (item) {
      var box = document.createElement("div");
      if (item.state === "pending") {
        fqLine(box, "p", "Saved on this device. Not sent yet.");
      } else {
        fqLine(box, "p", item.reason === FQ_REASON.unconfirmed ? "We could not confirm your message was sent." : "Your message was not sent.");
        if (item.reason) fqLine(box, "p", String(item.reason));
        if (item.errors && typeof item.errors === "object") {
          var list = document.createElement("ul");
          Object.keys(item.errors).forEach(function (name) {
            var messages = Array.isArray(item.errors[name]) ? item.errors[name] : [];
            messages.forEach(function (m) { fqLine(list, "li", name ? name + ": " + String(m) : String(m)); });
          });
          if (list.firstChild) box.appendChild(list);
        }
      }
      var discard = fqLine(box, "button", "Discard");
      discard.type = "button";
      discard.addEventListener("click", function () {
        fqDelete(item.id).catch(fqNothing).then(fqRefresh);
      });
      el.appendChild(box);
    });
}

function fqRefresh() {
  return fqAll().then(function (items) {
    fqForms.forEach(function (form) { fqRender(form, items); });
  }).catch(fqNothing);
}

// The page replays itself when there is no worker to do it, so the wait for one is bounded.
function fqWorkerFailed() {
  if (!fqSync) return;
  fqSync = false;
  fqPageReplay();
}

function fqRegisterSync() {
  if (!fqSync) return;
  var wait = new Promise(function (resolve, reject) { setTimeout(function () { reject(new Error("no worker")); }, 10000); });
  Promise.race([navigator.serviceWorker.ready, wait]).then(function (reg) {
    if (!reg || !reg.sync) throw new Error("no sync");
    return reg.sync.register(FQ_TAG);
  }).catch(fqWorkerFailed);
}

// Sweeps old items, then reports what the worker or an earlier replay settled: a sent item is
// announced once and deleted, a failed one is shown and its form filled in again.
// Called again when the worker reports a settlement. A form the visitor has edited since is not
// filled in over their typing, and its failed item is picked up on a later load instead.
function fqLoad(keepEdits, keepSent) {
  return fqSweep().then(fqAll).then(function (items) {
    var jobs = [];
    items.sort(function (a, b) { return a.createdAt - b.createdAt; }).forEach(function (item) {
      var forms = fqForms.filter(function (f) { return fqIdOf(f) === item.formId; });
      if (!forms.length) return;
      if (item.state === "sent") {
        forms.forEach(function (f) { fqNote(f, "Your earlier message was sent."); });
        // A refresh after the worker settled it only shows it. The next load shows it once more and deletes it.
        if (!keepSent) jobs.push(fqDelete(item.id));
      } else if (item.state === "failed" && !fqPrefilled[item.id]) {
        var open = forms.filter(function (f) { return !(keepEdits && f.bdFqDirty); });
        if (!open.length) return;
        fqPrefilled[item.id] = true;
        // The newest failed item is the last one filled in, so it is the draft being corrected.
        open.forEach(function (f) {
          f.bdFqDraft = item.id;
          fqPrefill(f, item.values || {});
        });
      }
    });
    if (fqSync && items.some(function (i) { return i.state === "pending"; })) fqRegisterSync();
    return Promise.all(jobs);
  }).then(fqRefresh, fqNothing);
}

// Without SyncManager (Safari, Firefox) the page does what the worker would have done.
function fqPageReplay() {
  if (fqSync || navigator.onLine === false) return Promise.resolve();
  return fqReplay().catch(fqNothing).then(function () { return fqLoad(true); });
}

// One token per form while the page is online. It is used for at most one queued item, then dropped.
function fqPrefetch() {
  if (navigator.onLine === false) return;
  var seen = {};
  fqForms.forEach(function (form) {
    var id = fqIdOf(form);
    if (seen[id] || fqTokens[id]) return;
    seen[id] = true;
    fqFetchToken(id).then(function (token) { if (token) fqTokens[id] = token; }).catch(fqNothing);
  });
}

// Replaces only the draft the visitor was correcting. Other failed items stay until discarded.
function fqDropDraft(id) {
  if (!id) return Promise.resolve();
  return fqDelete(id);
}

// A second submit while the first is still being saved would store the same message twice. The flag
// is set before the put and cleared after it, and the buttons are disabled in between.
function fqQueue(form, submitter) {
  if (form.bdFqBusy) return Promise.resolve();
  var formId = fqIdOf(form);
  // The failed item this form was filled in from, taken now so another form with the same id cannot change it.
  var draft = form.bdFqDraft;
  var item = { id: fqId(), formId: formId, values: fqValues(form, submitter), token: fqTokens[formId] || null, createdAt: Date.now(), state: "pending", attempted: false };
  fqTokens[formId] = null;
  form.bdFqBusy = true;
  var disabled = Array.prototype.filter.call(form.querySelectorAll('button, input[type="submit"], input[type="image"]'), function (b) { return !b.disabled; });
  disabled.forEach(function (b) { b.disabled = true; });
  function done() {
    form.bdFqBusy = false;
    disabled.forEach(function (b) { b.disabled = false; });
  }
  return fqPut(item).then(function () {
    // The prototype's reset, since a control named "reset" shadows form.reset. Nothing after it
    // depends on it succeeding.
    try { HTMLFormElement.prototype.reset.call(form); } catch (err) {}
    form.bdFqDirty = false;
    fqRegisterSync();
    if (form.bdFqDraft === draft) form.bdFqDraft = null;
    return fqDropDraft(draft).catch(fqNothing);
  }, function () {
    fqNote(form, "Could not save this on your device.");
  }).then(fqRefresh).then(done, done);
}

function fqSubmit(form, e) {
  if (e.defaultPrevented || !fqEligible(form)) return;
  // Online, the form posts as it always did and nothing stored is touched. The visitor discards a
  // failed copy themselves.
  if (navigator.onLine !== false) return;
  e.preventDefault();
  fqQueue(form, e.submitter);
}

function fqInit() {
  try {
    if (typeof indexedDB === "undefined" || !indexedDB || typeof Promise === "undefined") return;
  } catch (e) {
    return;
  }
  fqForms = Array.prototype.filter.call(document.forms, fqEligible);
  fqForms.forEach(function (form) {
    var status = document.createElement("div");
    status.setAttribute("role", "status");
    form.bdFqStatus = status;
    form.parentNode.insertBefore(status, form.nextSibling);
  });
  // On document in the bubble phase, so a form's own validation handlers have run first and a
  // submit they cancelled is left alone.
  document.addEventListener("submit", function (e) {
    if (fqForms.indexOf(e.target) >= 0) fqSubmit(e.target, e);
  });
  document.addEventListener("input", function (e) {
    var form = e.target && e.target.form;
    if (form && fqForms.indexOf(form) >= 0) form.bdFqDirty = true;
  });
  window.addEventListener("online", function () {
    fqPrefetch();
    fqPageReplay();
  });
  window.addEventListener("bd-pwa-worker-failed", fqWorkerFailed);
  if ("serviceWorker" in navigator) {
    navigator.serviceWorker.addEventListener("message", function (e) {
      if (e.data && e.data.type === "pwa-forms-settled") fqLoad(true, true);
    });
  }
  fqLoad().then(function () {
    fqPrefetch();
    return fqPageReplay();
  });
}

if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", fqInit);
else fqInit();

""";

    /// <summary>The periodic sync tag the worker listens for and the client registers.</summary>
    internal const string ContentSyncTag = "baryodev-pwa-content";

    private const string ShellVersionLine = "const SHELL_VERSION = \"\";";

    /// <summary>Builds the client script for a site served at a domain root.</summary>
    public string Client() => Client(string.Empty);

    /// <summary>Builds the client script.</summary>
    /// <param name="pathBase">
    /// The application's path base, as ASP.NET strips it before routing, with no trailing slash.
    /// Empty for a site at a domain root, which is the common case and the default.
    /// </param>
    /// <remarks>
    /// The path base has to be baked in here because the script's two absolute URLs, the report
    /// endpoint and the service worker, used to be written from the domain root. On a site served
    /// under a prefix both missed: install reports went to a path that does not exist, and the
    /// service worker registration failed outright, which silently costs the package its offline
    /// support. A service worker's scope is bounded by its own location, so a root registration
    /// could not have controlled a prefixed site even if the file had been found.
    ///
    /// </remarks>
    public string Client(string pathBase)
    {
        var o = _options.CurrentValue;
        var track = o.TrackInstalls ? "true" : "false";
        var funnelOn = o.TrackInstalls && o.TrackInstallFunnel ? "true" : "false";
        var useOn = o.TrackInstalls && o.TrackOfflineUse ? "true" : "false";

        // Normalised rather than trusted: a trailing slash here would produce "//sw.js", which
        // browsers read as a protocol-relative URL to a host named "sw.js".
        var basePath = J(pathBase.TrimEnd('/'));

        // The manifest's own display mode, so the script can tell an installed app in fullscreen
        // from a browser someone pressed F11 in. Both match (display-mode: fullscreen) and only
        // one of them is an install.
        var manifestDisplay = J(o.Manifest.Display ?? "standalone");

        var prompt = o.InstallPrompt;
        var appName = Coalesce(prompt.AppName, o.Manifest.ShortName, o.Manifest.Name, "this app");
        var accent = Coalesce(prompt.AccentColor, o.Manifest.ThemeColor, "#2563eb");
        var icon = Coalesce(prompt.IconUrl, o.Manifest.Icons.FirstOrDefault()?.Src, "");

        var promptEnabled = prompt.Enabled ? "true" : "false";
        var promptName = J(appName);
        var promptDescription = J(prompt.Description);
        var promptAccent = J(accent);
        var promptAccentText = J(ContrastText(accent));
        var promptIcon = J(icon);
        var hideOn = JsonSerializer.Serialize(prompt.HideOnPaths.Select(p => p.ToLowerInvariant()).ToArray());
        var minVisits = Math.Max(0, prompt.MinVisits).ToString(CultureInfo.InvariantCulture);
        var minScroll = Math.Clamp(prompt.MinScrollPercent, 0, 100).ToString(CultureInfo.InvariantCulture);
        var minSeconds = Math.Max(0, prompt.MinSecondsOnPage).ToString(CultureInfo.InvariantCulture);

        var update = o.UpdateNotice;
        var updateEnabled = update.Enabled ? "true" : "false";
        var updateText = J(string.IsNullOrWhiteSpace(update.Message) ? new PwaUpdateNoticeOptions().Message : update.Message);
        var updateButton = J(string.IsNullOrWhiteSpace(update.ButtonText) ? "Reload" : update.ButtonText);
        var updateDismiss = J(string.IsNullOrWhiteSpace(update.DismissText) ? "Dismiss" : update.DismissText);

        var offline = o.OfflineNotice;
        var offlineEnabled = offline.Enabled ? "true" : "false";
        var offlineText = J(string.IsNullOrWhiteSpace(offline.Message) ? new PwaOfflineNoticeOptions().Message : offline.Message);
        var offlineDismiss = J(string.IsNullOrWhiteSpace(offline.DismissText) ? "Dismiss" : offline.DismissText);

        var sync = o.ServiceWorker.ContentSync;
        var syncInterval = (Math.Max(1, (long)sync.MinIntervalHours) * 3600000L).ToString(CultureInfo.InvariantCulture);
        var contentSync = sync.Enabled
            ? $$"""
  // Content sync. Runs after the worker registers and never delays it or anything else. Every
  // condition is checked before asking, and any failure is swallowed.
  var SYNC_TAG = {{J(ContentSyncTag)}};
  var SYNC_INTERVAL = {{syncInterval}};

  function contentSync(reg) {
    if (!reg || !reg.periodicSync || !isInstalledMode(displayMode())) return;
    if (!navigator.permissions || !navigator.permissions.query) return;
    navigator.permissions.query({ name: "periodic-background-sync" }).then(function (s) {
      if (s && s.state === "granted") {
        return reg.periodicSync.register(SYNC_TAG, { minInterval: SYNC_INTERVAL });
      }
    }).catch(function () {});
  }
"""
            : $$"""
  // Content sync is off: a registration left by an earlier configuration is removed.
  var SYNC_TAG = {{J(ContentSyncTag)}};

  function contentSync(reg) {
    if (!reg || !reg.periodicSync) return;
    reg.periodicSync.getTags().then(function (tags) {
      if (tags && tags.indexOf(SYNC_TAG) >= 0) return reg.periodicSync.unregister(SYNC_TAG);
    }).catch(function () {});
  }
""";

        var forms = o.FormSync.Enabled ? FormsClient(o.FormSync) : FormsOffClient;

        return $$"""
// Generated by BaryoDev.Umbraco.Pwa. Registers the service worker and reports install status.
// Same report shape as @baryodev/pwa-kit, so either client works against this endpoint.
(function () {
  "use strict";

  var KEY = "bd_pwa_device";
  var TRACK = {{track}};
  var FUNNEL = {{funnelOn}};
  var FUNNEL_KEY = "bd_pwa_funnel";
  var USE = {{useOn}};
  var USE_KEY = "bd_pwa_use";
  var BASE = {{basePath}};
  var MANIFEST_DISPLAY = {{manifestDisplay}};

  var PROMPT = {{promptEnabled}};
  var APP_NAME = {{promptName}};
  var PROMPT_TEXT = {{promptDescription}};
  var ACCENT = {{promptAccent}};
  var ACCENT_TEXT = {{promptAccentText}};
  var ICON = {{promptIcon}};
  var HIDE_ON = {{hideOn}};
  var SHELL_KEY = "bd_pwa_shell";
  var DISMISS_KEY = "bd_pwa_dismissed";
  var VISITS_KEY = "bd_pwa_visits";
  var MIN_VISITS = {{minVisits}};
  var MIN_SCROLL = {{minScroll}};
  var MIN_SECONDS = {{minSeconds}};

  var UPDATE_NOTICE = {{updateEnabled}};
  var UPDATE_TEXT = {{updateText}};
  var UPDATE_BUTTON = {{updateButton}};
  var UPDATE_DISMISS = {{updateDismiss}};

  var OFFLINE_NOTICE = {{offlineEnabled}};
  var OFFLINE_TEXT = {{offlineText}};
  var OFFLINE_DISMISS = {{offlineDismiss}};

  // Held for the life of the page, and in sessionStorage. With localStorage blocked there is no
  // durable id, but sessionStorage still gives one id per tab. With both blocked there is nowhere
  // to keep an id at all: a new one per page load would store a new row per page view, so no id
  // is returned and nothing is reported.
  var ephemeral = null;

  function ephemeralId() {
    if (ephemeral) return ephemeral;
    try {
      var id = sessionStorage.getItem(KEY);
      if (!id) {
        id = "ephemeral-" + Math.random().toString(36).slice(2);
        sessionStorage.setItem(KEY, id);
      }
      ephemeral = id;
    } catch (e) {
      ephemeral = null;
    }
    return ephemeral;
  }

  function deviceId() {
    try {
      var id = localStorage.getItem(KEY);
      if (!id) {
        id = (crypto && crypto.randomUUID && crypto.randomUUID()) ||
             Math.random().toString(36).slice(2) + Date.now().toString(36);
        localStorage.setItem(KEY, id);
      }
      return id;
    } catch (e) {
      // localStorage blocked. Falls back to one id per tab, or null when sessionStorage is
      // blocked too.
      return ephemeralId();
    }
  }

  function displayMode() {
    var modes = ["fullscreen", "standalone", "minimal-ui"];
    for (var i = 0; i < modes.length; i++) {
      if (window.matchMedia && window.matchMedia("(display-mode: " + modes[i] + ")").matches) {
        return modes[i];
      }
    }
    // iOS reports installed home-screen apps here rather than via display-mode.
    if (navigator.standalone) return "standalone";
    return "browser";
  }

  function platform() {
    var ua = navigator.userAgent;
    if (/iPhone|iPad|iPod/.test(ua)) return "ios";
    if (/Android/.test(ua)) return "android";
    if (/Windows/.test(ua)) return "windows";
    if (/Mac OS X|Macintosh/.test(ua)) return "macos";
    if (/Linux/.test(ua)) return "linux";
    return "other";
  }

  // Whether a display mode means the app was installed, rather than merely that the window looks
  // like an app. standalone and minimal-ui are only reachable from an installed app. fullscreen is
  // not: (display-mode: fullscreen) also matches a browser someone put into fullscreen, so it
  // counts only when this site's manifest actually asked for fullscreen. Without that check every
  // visitor who pressed F11 was recorded as an install.
  function isInstalledMode(mode) {
    if (mode === "standalone" || mode === "minimal-ui") return true;
    if (mode === "fullscreen") return MANIFEST_DISPLAY === "fullscreen";
    return false;
  }

  // Asks the controlling worker which shell it is. Calls back once with the answer, or with null
  // when there is no controller, no answer within the timeout, or anything throws.
  function shellInfo(cb) {
    var done = false;
    function finish(v) {
      if (done) return;
      done = true;
      cb(v);
    }
    try {
      var controller = "serviceWorker" in navigator && navigator.serviceWorker.controller;
      if (!controller) { finish(null); return; }
      var channel = new MessageChannel();
      channel.port1.onmessage = function (e) {
        var d = e.data;
        finish(d && typeof d.shellVersion === "string" ? d : null);
      };
      controller.postMessage({ type: "shell-version" }, [channel.port2]);
      setTimeout(function () { finish(null); }, 500);
    } catch (e) {
      finish(null);
    }
  }

  function report(forceInstalled, funnelOnly) {
    if (!TRACK) return;
    var id = deviceId();
    // No storage at all: there is no stable id to send, and a made-up one per page load would
    // add a row per page view. Send nothing.
    if (!id) return;
    var mode = displayMode();
    var installed = forceInstalled || isInstalledMode(mode);
    var body = {
      deviceId: id,
      // Only rewritten when the install actually happened and the window has not caught up yet,
      // which is the appinstalled event firing while the page is still in a tab.
      displayMode: forceInstalled && mode === "browser" ? "standalone" : mode,
      platform: platform(),
      installed: installed
    };
    // Tells the server this standalone is not a launch of the app.
    if (forceInstalled) body.installEvent = true;
    // The report never waits for the worker. It carries what the last launch stored, and the
    // worker's answer is kept for the next launch.
    // Only from a controlled page: without a controller the stored values may describe a worker
    // that no longer runs here.
    var stored = "serviceWorker" in navigator && navigator.serviceWorker.controller ? storedShell() : null;
    if (stored) {
      body.shellVersion = stored.shellVersion;
      if (typeof stored.shellUpdatedAt === "string") body.shellUpdatedAt = stored.shellUpdatedAt;
    }
    if (FUNNEL) {
      var f = storedFunnel();
      if (f.eligibleAt) body.promptEligibleAt = f.eligibleAt;
      if (f.shownAt) body.promptShownAt = f.shownAt;
      if (f.outcome) body.promptOutcome = f.outcome;
      if (typeof f.dismissCount === "number") body.dismissCount = f.dismissCount;
    }
    // Like the shell version: what the last launch stored, never a wait for the worker. Only the
    // month and two numbers, nothing about which requests they were.
    var use = USE && stored ? storedUse() : null;
    if (use) {
      body.offlineMonth = use.offlineMonth;
      body.offlineLaunches = use.offlineLaunches;
      body.cacheServedCount = use.cacheServed;
    }
    // Not a page load: the server leaves the launch count and launch fields alone.
    if (funnelOnly) body.funnelOnly = true;
    send(body);
    shellInfo(function (shell) {
      if (!shell) return;
      try {
        var rec = { shellVersion: shell.shellVersion };
        if (typeof shell.shellUpdatedAt === "string") rec.shellUpdatedAt = shell.shellUpdatedAt;
        localStorage.setItem(SHELL_KEY, JSON.stringify(rec));
      } catch (e) {}
      if (USE && validUse(shell)) {
        try {
          localStorage.setItem(USE_KEY, JSON.stringify({
            offlineMonth: shell.offlineMonth,
            offlineLaunches: shell.offlineLaunches,
            cacheServed: shell.cacheServed
          }));
        } catch (e) {}
      }
    });
  }

  // Off now: a value stored while it was on is removed rather than left behind.
  if (!USE) {
    try { localStorage.removeItem(USE_KEY); } catch (e) {}
  }

  function validUse(rec) {
    return !!rec && typeof rec.offlineMonth === "string" &&
      Number.isInteger(rec.offlineLaunches) && rec.offlineLaunches >= 0 &&
      Number.isInteger(rec.cacheServed) && rec.cacheServed >= 0;
  }

  function storedUse() {
    try {
      var rec = JSON.parse(localStorage.getItem(USE_KEY) || "null");
      return validUse(rec) ? rec : null;
    } catch (e) {
      return null;
    }
  }

  function storedShell() {
    try {
      var rec = JSON.parse(localStorage.getItem(SHELL_KEY) || "null");
      return rec && typeof rec.shellVersion === "string" ? rec : null;
    } catch (e) {
      return null;
    }
  }

  // The last recorded funnel, so a report still carries a change that localStorage refused.
  var funnelMemo = null;

  function storedFunnel() {
    if (funnelMemo) return JSON.parse(JSON.stringify(funnelMemo));
    try {
      var rec = JSON.parse(localStorage.getItem(FUNNEL_KEY) || "null");
      return rec && typeof rec === "object" ? rec : {};
    } catch (e) {
      return {};
    }
  }

  // Keeps the funnel in localStorage and reports it only when the stored state changed. eligibleAt
  // is first-seen, shownAt is the latest. Only ever called with FUNNEL on.
  function recordFunnel(change) {
    var f = storedFunnel();
    var before = JSON.stringify(f);
    change(f);
    var after = JSON.stringify(f);
    if (after === before) return;
    funnelMemo = f;
    try { localStorage.setItem(FUNNEL_KEY, after); } catch (e) {}
    report(false, true);
  }

  if (FUNNEL) {
    window.addEventListener("beforeinstallprompt", function () {
      recordFunnel(function (f) { if (!f.eligibleAt) f.eligibleAt = new Date().toISOString(); });
    });
  }

  function send(body) {
    try {
      // keepalive so the report survives the page being closed right after launch.
      fetch(BASE + "/umbraco/pwa/api/report", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
        keepalive: true
      }).catch(function () {});
    } catch (e) {
      // Telemetry must never break the site it is measuring.
    }
  }

{{contentSync}}
{{forms}}  if ("serviceWorker" in navigator) {
    window.addEventListener("load", function () {
      // Scope stated explicitly. A worker controls only URLs at or below its own location, so on a
      // prefixed site the default scope would already be right, but saying it makes the intent
      // legible and fails loudly rather than silently if the two ever disagree.
      navigator.serviceWorker
        .register(BASE + "/sw.js", { scope: BASE + "/" })
        .catch(function () { window.dispatchEvent(new Event("bd-pwa-worker-failed")); });
      // Own chain: register() can resolve while the worker still installs, and ready resolves with
      // a registration that has an active worker, which periodicSync.register needs.
      navigator.serviceWorker.ready
        .then(function (reg) { contentSync(reg); })
        .catch(function () {});
    });
  }

  report(false);
  window.addEventListener("appinstalled", function () { report(true); });

  // ---- install prompt -------------------------------------------------------
  //
  // Two different problems wearing one banner. On Android, Chrome fires
  // beforeinstallprompt and hides its own UI behind a menu, so we hold the event and give the
  // visitor a real button. On iOS there is no event and no API at all, so the only thing that
  // can be done is to tell them which buttons to press.

  var deferred = null;

  function dismissed() {
    try { return !!localStorage.getItem(DISMISS_KEY); } catch (e) { return false; }
  }

  function dismiss() {
    try { localStorage.setItem(DISMISS_KEY, "1"); } catch (e) {}
    var el = document.getElementById("bd-pwa-install");
    if (el) el.remove();
  }

  // Visits are counted by calendar day, once per page load, so a burst of page views in one
  // sitting is one visit. Storage blocked means the count stays at 1.
  function countVisit() {
    var today = new Date().toISOString().slice(0, 10);
    try {
      var rec = JSON.parse(localStorage.getItem(VISITS_KEY) || "null");
      if (!rec || typeof rec.n !== "number") rec = { n: 0, last: "" };
      if (rec.last !== today) {
        rec.n += 1;
        rec.last = today;
        localStorage.setItem(VISITS_KEY, JSON.stringify(rec));
      }
      return rec.n;
    } catch (e) {
      return 1;
    }
  }

  // Calls ready once, when the visitor has scrolled far enough or stayed long enough on this page.
  // A threshold of zero means that half of the rule is already met, so either one at zero makes
  // the visitor engaged straight away.
  function whenEngaged(ready) {
    if (countVisit() < MIN_VISITS) return;
    if (MIN_SCROLL <= 0 || MIN_SECONDS <= 0) { ready(); return; }

    var done = false;
    var timer = null;
    function fire() {
      if (done) return;
      done = true;
      window.removeEventListener("scroll", onScroll);
      if (timer) clearTimeout(timer);
      ready();
    }
    function onScroll() {
      var doc = document.documentElement;
      var scrollable = doc.scrollHeight - window.innerHeight;
      var pct = scrollable <= 0 ? 100 : ((window.pageYOffset || doc.scrollTop) / scrollable) * 100;
      if (pct >= MIN_SCROLL) fire();
    }
    if (MIN_SCROLL > 0) window.addEventListener("scroll", onScroll, { passive: true });
    if (MIN_SECONDS > 0) timer = setTimeout(fire, MIN_SECONDS * 1000);
  }

  function isIos() {
    var ua = navigator.userAgent;
    return /iphone|ipad|ipod/i.test(ua) ||
           (navigator.platform === "MacIntel" && navigator.maxTouchPoints > 1);
  }

  // Same normalisation as the service worker, and for the same reason: /Umbraco/ and /%75mbraco/
  // both serve the backoffice, so a raw pathname comparison shows the install prompt there.
  function normalisePath(pathname) {
    var p = pathname;
    try {
      p = decodeURIComponent(p);
    } catch (e) {
      // Malformed escape. The raw form can only fail to match, which just shows the prompt.
    }
    return p.toLowerCase();
  }

  function suppressedHere() {
    var path = normalisePath(location.pathname);
    // HIDE_ON holds site-relative prefixes, so drop the deployment base first.
    var base = normalisePath(BASE);
    if (base && (path === base || path.indexOf(base + "/") === 0)) path = path.slice(base.length) || "/";
    for (var i = 0; i < HIDE_ON.length; i++) {
      if (path.indexOf(HIDE_ON[i]) === 0) return true;
    }
    return false;
  }

  function banner(bodyHtml, withButton) {
    if (document.getElementById("bd-pwa-install")) return;

    var wrap = document.createElement("div");
    wrap.id = "bd-pwa-install";
    wrap.setAttribute("role", "dialog");
    wrap.setAttribute("aria-label", "Install " + APP_NAME);
    wrap.style.cssText = [
      "position:fixed", "left:12px", "right:12px", "bottom:12px", "z-index:2147483000",
      "max-width:480px", "margin:0 auto", "display:flex", "gap:12px", "align-items:center",
      "padding:12px 14px", "border-radius:12px", "background:#fff", "color:#111",
      "box-shadow:0 6px 28px rgba(0,0,0,.18)", "border:1px solid rgba(0,0,0,.08)",
      "font:14px/1.4 system-ui,-apple-system,Segoe UI,Roboto,sans-serif"
    ].join(";");

    if (ICON) {
      var img = document.createElement("img");
      img.src = ICON;
      img.alt = "";
      img.width = 40;
      img.height = 40;
      img.style.cssText = "border-radius:9px;flex:0 0 auto";
      wrap.appendChild(img);
    }

    var text = document.createElement("div");
    text.style.cssText = "flex:1 1 auto;min-width:0";
    // Built from configured values only, never from anything a visitor supplied.
    text.innerHTML = bodyHtml;
    wrap.appendChild(text);

    if (withButton) {
      var install = document.createElement("button");
      install.type = "button";
      install.textContent = "Install";
      install.style.cssText = [
        "flex:0 0 auto", "border:0", "cursor:pointer", "border-radius:8px",
        "padding:9px 14px", "font-weight:600", "font-size:14px",
        "background:" + ACCENT, "color:" + ACCENT_TEXT
      ].join(";");
      install.addEventListener("click", function () {
        if (!deferred) return;
        var ev = deferred;
        ev.prompt();
        if (FUNNEL) {
          recordFunnel(function (f) { f.shownAt = new Date().toISOString(); });
        }
        ev.userChoice.then(function (choice) {
          if (FUNNEL && choice) {
            var outcome = choice.outcome === "accepted" ? "accepted" : choice.outcome === "dismissed" ? "dismissed" : null;
            if (outcome) {
              recordFunnel(function (f) {
                f.outcome = outcome;
                if (outcome === "dismissed") f.dismissCount = (typeof f.dismissCount === "number" ? f.dismissCount : 0) + 1;
              });
            }
          }
          deferred = null;
          dismiss();
        });
      });
      wrap.appendChild(install);
    }

    var close = document.createElement("button");
    close.type = "button";
    close.setAttribute("aria-label", "Dismiss");
    close.textContent = "\u00d7";
    close.style.cssText =
      "flex:0 0 auto;border:0;background:none;cursor:pointer;font-size:22px;line-height:1;color:#666;padding:0 4px";
    close.addEventListener("click", dismiss);
    wrap.appendChild(close);

    document.body.appendChild(wrap);
  }

  function escapeHtml(v) {
    return String(v == null ? "" : v).replace(/[&<>"']/g, function (c) {
      return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c];
    });
  }

  function maybePrompt() {
    if (!PROMPT) return;
    if (dismissed()) return;
    if (suppressedHere()) return;
    if (displayMode() !== "browser") return; // already installed

    if (isIos()) {
      whenEngaged(function () {
        banner(
          "<strong>Install " + escapeHtml(APP_NAME) + "</strong><br>" +
          "Tap Share, then <strong>Add to Home Screen</strong>.",
          false
        );
      });
      return;
    }

    // Non-iOS: wait for the browser to say the site qualifies. Showing an Install button that
    // cannot install anything is worse than showing nothing.
    // The event is held until the visitor is engaged, so it can fire before the banner may show.
    var engaged = false;
    function show() {
      if (!engaged || !deferred) return;
      banner(
        "<strong>Install " + escapeHtml(APP_NAME) + "</strong><br>" + escapeHtml(PROMPT_TEXT),
        true
      );
    }
    window.addEventListener("beforeinstallprompt", function (e) {
      e.preventDefault();
      deferred = e;
      show();
    });
    whenEngaged(function () { engaged = true; show(); });
  }

  // ---- update notice --------------------------------------------------------
  //
  // The worker skips waiting and claims its clients, so a new version takes over an open page at
  // once while the page keeps the scripts it loaded. This says so and offers a reload. A page that
  // loaded without a controller is on its first install, where the claim is not an update.

  // One small status element with an optional action, shaped so another notice can reuse it.
  // Pinned to the top: the install banner owns the bottom edge. Notices stack below each other
  // in NOTICE_IDS order, so the update and offline notices never overlap.
  var NOTICE_IDS = ["bd-pwa-update", "bd-pwa-offline"];

  function stackNotices() {
    var top = 12;
    for (var i = 0; i < NOTICE_IDS.length; i++) {
      var el = document.getElementById(NOTICE_IDS[i]);
      if (!el) continue;
      el.style.top = top + "px";
      top += el.offsetHeight + 8;
    }
  }

  function notice(id, text, buttonText, onClick, dismissText) {
    if (document.getElementById(id)) return;
    var wrap = document.createElement("div");
    wrap.id = id;
    wrap.setAttribute("role", "status");
    wrap.style.cssText = [
      "position:fixed", "left:12px", "right:12px", "top:12px", "z-index:2147483000",
      "max-width:360px", "margin:0 auto", "display:flex", "gap:12px", "align-items:center",
      "padding:10px 12px", "border-radius:10px", "background:#fff", "color:#111",
      "box-shadow:0 6px 28px rgba(0,0,0,.18)", "border:1px solid rgba(0,0,0,.08)",
      "font:14px/1.4 system-ui,-apple-system,Segoe UI,Roboto,sans-serif"
    ].join(";");

    var label = document.createElement("span");
    label.style.cssText = "flex:1 1 auto;min-width:0";
    label.textContent = text;
    wrap.appendChild(label);

    if (buttonText) {
      var button = document.createElement("button");
      button.type = "button";
      button.textContent = buttonText;
      button.style.cssText = [
        "flex:0 0 auto", "border:0", "cursor:pointer", "border-radius:8px",
        "padding:7px 12px", "font-weight:600", "font-size:14px",
        "background:" + ACCENT, "color:" + ACCENT_TEXT
      ].join(";");
      button.addEventListener("click", onClick);
      wrap.appendChild(button);
    }

    var close = document.createElement("button");
    close.type = "button";
    close.setAttribute("aria-label", dismissText);
    close.textContent = "×";
    close.style.cssText =
      "flex:0 0 auto;border:0;background:none;cursor:pointer;font-size:22px;line-height:1;color:#666;padding:0 4px";
    close.addEventListener("click", function () {
      if (wrap.parentNode) wrap.parentNode.removeChild(wrap);
      stackNotices();
    });
    wrap.appendChild(close);

    document.body.appendChild(wrap);
    stackNotices();
  }

  if (UPDATE_NOTICE && "serviceWorker" in navigator && navigator.serviceWorker.controller) {
    navigator.serviceWorker.addEventListener("controllerchange", function () {
      if (suppressedHere()) return;
      var show = function () {
        notice("bd-pwa-update", UPDATE_TEXT, UPDATE_BUTTON, function () { location.reload(); }, UPDATE_DISMISS);
      };
      if (document.body) show();
      else document.addEventListener("DOMContentLoaded", show);
    });
  }

  // ---- offline notice -------------------------------------------------------
  //
  // Shown while the browser reports no connection, including at load, and removed on return.

  if (OFFLINE_NOTICE) {
    var showOffline = function () {
      if (suppressedHere()) return;
      var show = function () {
        notice("bd-pwa-offline", OFFLINE_TEXT, null, null, OFFLINE_DISMISS);
      };
      if (document.body) show();
      else document.addEventListener("DOMContentLoaded", function () {
        // The connection may have come back before the page finished loading.
        if (navigator.onLine === false) show();
      });
    };
    window.addEventListener("offline", showOffline);
    window.addEventListener("online", function () {
      var el = document.getElementById("bd-pwa-offline");
      if (el && el.parentNode) el.parentNode.removeChild(el);
      stackNotices();
    });
    if (navigator.onLine === false) showOffline();
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", maybePrompt);
  } else {
    maybePrompt();
  }
})();
""";
    }

    private static string J(string value) => JsonSerializer.Serialize(value);

    // Black text on light accents, white on dark, white when the value is not a #rgb or #rrggbb colour.
    private static string ContrastText(string color)
    {
        var hex = color.Trim();
        if (!hex.StartsWith('#')) return "#fff";
        hex = hex[1..];
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => new string(c, 2)));
        if (hex.Length != 6 ||
            !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return "#fff";

        static double Lin(int v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        var lum = 0.2126 * Lin((rgb >> 16) & 0xFF) + 0.7152 * Lin((rgb >> 8) & 0xFF) + 0.0722 * Lin(rgb & 0xFF);
        // Black wins when its contrast ratio against the accent beats white's.
        return (lum + 0.05) / 0.05 > 1.05 / (lum + 0.05) ? "#000" : "#fff";
    }

    private static string Coalesce(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)) ?? string.Empty;
}
