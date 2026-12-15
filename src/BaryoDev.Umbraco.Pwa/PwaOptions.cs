namespace BaryoDev.Umbraco.Pwa;

/// <summary>
/// Configuration, bound from the <c>BaryoDev:Pwa</c> section of appsettings.
/// Every setting has a working default: the package is useful with no configuration at all.
/// </summary>
public class PwaOptions
{
    public const string SectionName = "BaryoDev:Pwa";

    /// <summary>
    /// Record install reports. Turning this off leaves the install prompt and the service worker
    /// working while collecting nothing, which is the right setting for a site that wants the
    /// app behaviour but no adoption data at all.
    /// </summary>
    public bool TrackInstalls { get; set; } = true;

    /// <summary>
    /// Drop reports from browsers that have only ever been seen in a normal tab. Off by default,
    /// because the browser-only rows are the denominator that makes an install rate meaningful.
    /// Turn it on to store nothing until someone actually installs.
    /// </summary>
    public bool TrackInstalledOnly { get; set; }

    /// <summary>
    /// Also record the install funnel: when the browser offered installation, when the prompt was
    /// shown, and whether the visitor accepted or dismissed it. Off by default. With
    /// <see cref="TrackInstalls"/> off nothing is recorded whatever this says. With
    /// <see cref="TrackInstalledOnly"/> on, rows are not stored before install, so dismissals
    /// cannot be counted.
    /// </summary>
    public bool TrackInstallFunnel { get; set; }

    /// <summary>
    /// Also count offline launches and requests answered from the cache, per calendar month (UTC).
    /// Only two numbers and the month are kept: no URLs, paths or per-request data. Off by default.
    /// With it off the worker counts nothing, the client sends nothing and the server stores
    /// nothing. With <see cref="TrackInstalls"/> off nothing is recorded whatever this says.
    /// </summary>
    public bool TrackOfflineUse { get; set; }

    /// <summary>
    /// Off by default. On stores, for each device that is first seen installed while this is on, one
    /// bit per day since install (63 days) and the time of its last app launch, so the dashboard can
    /// show whether installs stick. Off stores nothing new. With <see cref="TrackInstalls"/> off
    /// nothing is recorded whatever this says. Not related to <see cref="RetentionDays"/>, which
    /// deletes old rows. Note that <see cref="RetentionDays"/> deletes devices not seen for that many
    /// days, so between 1 and 30 churned installs leave the day 30 count and retention reads high.
    /// </summary>
    public bool TrackActiveDays { get; set; }

    /// <summary>
    /// Delete rows not seen for this many days. Zero, the default, keeps everything forever.
    /// </summary>
    /// <remarks>
    /// Recommended: <c>400</c>. The default stays zero so an upgrade never deletes stored rows
    /// without the site asking for it.
    /// </remarks>
    public int RetentionDays { get; set; }

    /// <summary>
    /// Serve a generated <c>/manifest.webmanifest</c> and <c>/sw.js</c> from the site root.
    /// Turn this off if the site already ships its own, which is the only case where the two
    /// would fight: a service worker's scope is its own directory, so it has to be at the root.
    /// </summary>
    public bool ServeAssets { get; set; } = true;

    /// <summary>
    /// The most install reports one caller can have stored per minute. Zero turns the limit off.
    /// </summary>
    /// <remarks>
    /// The report endpoint is anonymous by necessity, and it inserts a row for each novel
    /// <c>deviceId</c>, which the client generates. A loop with fresh ids inserts rows without
    /// limit. <see cref="RetentionDays"/> is the real bound, because a table that deletes rows not
    /// seen for N days cannot grow forever whatever is posted at it. This is the cheaper first
    /// bound in front of it.
    ///
    /// Deliberately generous. Genuine traffic is one report per launch per device, but the
    /// partition is the caller's address (the /64 prefix for IPv6, the full address for IPv4), and
    /// every visitor behind one corporate proxy or CDN egress shares it. A tight limit would drop real reports from exactly the kind of site most
    /// worth counting. If your site sits behind a proxy, configure forwarded headers so this sees
    /// the visitor rather than the proxy, or set this to zero and rely on retention.
    ///
    /// The address is used to partition the limiter and is never written anywhere.
    /// <c>SECURITY.md</c> promises no column identifies a visitor, and that stays true: this
    /// touches an address in memory for the length of one request.
    /// </remarks>
    public int MaxReportsPerMinute { get; set; } = 120;

    /// <summary>
    /// Mark responses rendered for a signed-in visitor as <c>Cache-Control: private</c>, so the
    /// service worker does not store them.
    /// </summary>
    /// <remarks>
    /// On by default, and it is a security default rather than a preference. Cache Storage is
    /// scoped to the origin and the browser profile, not to the visitor, so a member's pages cached
    /// there are served to whoever picks the device up next. Umbraco sends no cache headers of its
    /// own, so without this the worker sees nothing telling it to decline.
    ///
    /// A response that already carries a <c>Cache-Control</c> header is never overridden.
    ///
    /// A service worker cannot read <c>Set-Cookie</c>, so a response that sets a per-visitor cookie
    /// on an anonymous page is not detected here. Send <c>Cache-Control: private</c> on those pages
    /// yourself, or they may be cached for offline use.
    ///
    /// Turn it off only if you are setting the header yourself, or you have decided that pages
    /// behind your sign-in are not sensitive on a shared device.
    /// </remarks>
    public bool MarkSignedInResponsesPrivate { get; set; } = true;

    public PwaManifestOptions Manifest { get; set; } = new();

    public PwaServiceWorkerOptions ServiceWorker { get; set; } = new();

    public PwaInstallPromptOptions InstallPrompt { get; set; } = new();

    public PwaUpdateNoticeOptions UpdateNotice { get; set; } = new();

    public PwaOfflineNoticeOptions OfflineNotice { get; set; } = new();

    /// <summary>
    /// Queueing form submissions made offline. Off by default.
    /// </summary>
    public PwaFormSyncOptions FormSync { get; set; } = new();
}

/// <summary>
/// Settings for sending form submissions made while offline once the connection returns.
/// </summary>
/// <remarks>
/// With <see cref="Enabled"/> false, which is the default, nothing changes and both endpoints under
/// <c>/umbraco/pwa/api/forms-sync</c> answer 404. Turned on, they need an
/// <see cref="Services.IPwaFormSubmissionHandler"/> registered by the site.
///
/// The POST origin check compares the Origin header with the request's own scheme and host, and the
/// rate limit partitions by the remote address. A site behind a TLS-terminating proxy must enable
/// forwarded headers (<c>UseForwardedHeaders</c>), or every visitor is refused and every visitor
/// shares one address and one budget.
/// </remarks>
public class PwaFormSyncOptions
{
    /// <summary>Off by default. With it off nothing changes.</summary>
    public bool Enabled { get; set; }

    /// <summary>The ids of the forms that may be queued. Empty by default, so no form is.</summary>
    public List<string> FormIds { get; set; } = new();

    /// <summary>
    /// How long a queued submission is kept on the device, in hours. Read as 1 to 720.
    /// </summary>
    public int MaxAgeHours { get; set; } = 72;

    /// <summary>
    /// How long a submission token stays valid, in hours. Read as 1 to 720.
    /// </summary>
    public int TokenLifetimeHours { get; set; } = 72;

    /// <summary>
    /// The most requests one caller can make to the forms sync endpoints per minute before they
    /// answer 429. The caller is the address, or the /64 prefix for IPv6, and is never stored. Both
    /// endpoints share the budget. Zero turns the limit off.
    /// </summary>
    public int MaxRequestsPerMinute { get; set; } = 30;
}

internal static class PwaFormSyncLimits
{
    internal static TimeSpan MaxAge(PwaFormSyncOptions options) =>
        TimeSpan.FromHours(Math.Clamp(options.MaxAgeHours, 1, 720));

    internal static TimeSpan TokenLifetime(PwaFormSyncOptions options) =>
        TimeSpan.FromHours(Math.Clamp(options.TokenLifetimeHours, 1, 720));
}

/// <summary>
/// The small notice shown while the visitor's browser reports that it is offline, and removed when
/// the connection returns.
/// </summary>
/// <remarks>
/// Hidden on <see cref="PwaInstallPromptOptions.HideOnPaths"/>. It can be dismissed.
/// </remarks>
public class PwaOfflineNoticeOptions
{
    /// <summary>
    /// Off by default. Turn it on with <c>OfflineNotice:Enabled</c> set to <c>true</c> in appsettings.
    /// </summary>
    public bool Enabled { get; set; }

    public string Message { get; set; } = "You are offline. Some pages may not load until the connection is back.";

    /// <summary>The accessible label of the dismiss button. Blank falls back to the default.</summary>
    public string DismissText { get; set; } = "Dismiss";
}

/// <summary>
/// The small notice shown when a new version of the site has taken over a page that is already
/// open. The new service worker activates at once, so the page keeps running old scripts until it
/// is reloaded. The notice offers that reload and never does it by itself.
/// </summary>
/// <remarks>
/// Never shown on a visitor's first install, and hidden on
/// <see cref="PwaInstallPromptOptions.HideOnPaths"/>.
/// </remarks>
public class PwaUpdateNoticeOptions
{
    /// <summary>
    /// Off by default. Turn it on with <c>UpdateNotice:Enabled</c> set to <c>true</c> in appsettings.
    /// </summary>
    public bool Enabled { get; set; }

    public string Message { get; set; } = "A new version is available.";

    /// <summary>The reload button.</summary>
    public string ButtonText { get; set; } = "Reload";

    /// <summary>The accessible label of the dismiss button. Blank falls back to the default.</summary>
    public string DismissText { get; set; } = "Dismiss";
}

/// <summary>
/// The "add this to your home screen" banner. Without one, most visitors never discover the site
/// is installable at all: Chrome buries its own prompt, and iOS has no prompt whatsoever.
/// </summary>
public class PwaInstallPromptOptions
{
    /// <summary>On by default. An installable site nobody is told about is not much use.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Falls back to the manifest short name, then the manifest name.</summary>
    public string? AppName { get; set; }

    public string Description { get; set; } =
        "Add it to your home screen for a full-screen, app-like experience.";

    /// <summary>Colours the install button. Falls back to the manifest theme colour.</summary>
    public string? AccentColor { get; set; }

    /// <summary>Shown beside the text. Falls back to the first manifest icon.</summary>
    public string? IconUrl { get; set; }

    /// <summary>
    /// Path prefixes where the prompt is suppressed. The backoffice is excluded by default:
    /// an editor does not need to be asked to install the site they are editing.
    /// </summary>
    public List<string> HideOnPaths { get; set; } = new() { "/umbraco" };

    /// <summary>
    /// The visit on which the prompt may first appear. Visits are counted by day, so 2 means the
    /// visitor has come back on a later day. 0 or 1 allows it on the first visit.
    /// </summary>
    public int MinVisits { get; set; } = 2;

    /// <summary>
    /// Percent of the page the visitor must scroll before the prompt shows (0 to 100). Either this
    /// or <see cref="MinSecondsOnPage"/> is enough. Set both to 0 to skip the engagement wait.
    /// </summary>
    public int MinScrollPercent { get; set; } = 50;

    /// <summary>
    /// Seconds on one page before the prompt shows, if the visitor has not scrolled far enough.
    /// Set to 0 to turn the timer off.
    /// </summary>
    public int MinSecondsOnPage { get; set; } = 30;
}

/// <summary>The web app manifest, which is what makes a site installable at all.</summary>
public class PwaManifestOptions
{
    /// <summary>The manifest says <c>App</c> when unset, and the readiness check fails.</summary>
    public string? Name { get; set; }

    /// <summary>Shown under the home-screen icon, where space is tight. Defaults to Name.</summary>
    public string? ShortName { get; set; }

    public string? Description { get; set; }

    /// <summary>standalone | fullscreen | minimal-ui | browser.</summary>
    public string Display { get; set; } = "standalone";

    public string StartUrl { get; set; } = "/";

    /// <summary>
    /// Optional manifest scope, a root-relative path such as <c>/app/</c>. When set it is emitted
    /// as <c>scope</c>, and the readiness check names shortcuts that point outside it.
    /// </summary>
    public string? Scope { get; set; }

    /// <summary>Colours the OS chrome around the installed app.</summary>
    public string ThemeColor { get; set; } = "#ffffff";

    public string BackgroundColor { get; set; } = "#ffffff";

    /// <summary>
    /// Icon media paths. Android needs 192 and 512; iOS uses the apple-touch-icon link instead.
    /// Without at least one 192 and one 512, Chrome will not offer to install the site.
    /// </summary>
    public List<PwaIcon> Icons { get; set; } = new();

    /// <summary>
    /// Screenshots for the install dialogue. Chrome shows the richer dialogue on mobile when at
    /// least one has <see cref="PwaScreenshot.FormFactor"/> "narrow", and on desktop when at least
    /// one has "wide". The key is omitted when empty.
    /// </summary>
    public List<PwaScreenshot> Screenshots { get; set; } = new();

    /// <summary>
    /// App shortcuts, shown on long-press of the installed icon on Android and in the desktop
    /// jump list. An entry without a Name or a Url is left out of the manifest and the readiness
    /// check names it. The key is omitted when no valid entry remains. iOS ignores shortcuts.
    /// </summary>
    public List<PwaShortcut> Shortcuts { get; set; } = new();

    /// <summary>
    /// Registers the installed app in the share sheet. Unset by default, so no <c>share_target</c>
    /// is written. The package has no receiving endpoint: <see cref="PwaShareTarget.Action"/> is a
    /// page or controller on the site that reads the shared values. Works on Android and desktop
    /// Chromium, and iOS does not support share targets.
    /// </summary>
    public PwaShareTarget? ShareTarget { get; set; }

    /// <summary>
    /// Controls whether launching the app opens a new window or focuses an existing one.
    /// One of "auto", "focus-existing", "navigate-existing" or "navigate-new". An unrecognised
    /// value is ignored and the key is left out of the manifest.
    /// </summary>
    /// <remarks>
    /// Null by default, so the key is omitted and browsers keep doing whatever they did before.
    /// "navigate-existing" is the setting most app-like sites want, since the browser default opens
    /// a fresh window on every launch, but choosing it here would change behaviour for every site
    /// upgrading from 0.3.0 without anyone asking for it.
    /// </remarks>
    public string? LaunchHandler { get; set; }

    /// <summary>
    /// The orientation the installed app locks to: any, natural, landscape, landscape-primary,
    /// landscape-secondary, portrait, portrait-primary or portrait-secondary. Unset by default, so
    /// the key is omitted and the device decides. An unrecognised value is left out of the manifest.
    /// </summary>
    public string? Orientation { get; set; }
}

public class PwaIcon
{
    public string Src { get; set; } = string.Empty;

    /// <summary>e.g. "192x192".</summary>
    public string Sizes { get; set; } = string.Empty;

    public string Type { get; set; } = "image/png";

    /// <summary>"any" or "maskable". A maskable icon avoids the white circle on Android.</summary>
    public string? Purpose { get; set; }

    /// <summary>Set on the icons made from the chosen media image, which have no file under wwwroot.</summary>
    internal bool FromMedia { get; set; }
}

public class PwaScreenshot
{
    public string Src { get; set; } = string.Empty;

    /// <summary>e.g. "1080x1920".</summary>
    public string Sizes { get; set; } = string.Empty;

    public string Type { get; set; } = "image/png";

    /// <summary>
    /// "narrow" or "wide". Mobile needs a narrow screenshot and desktop needs a wide one for the
    /// richer install dialogue. Anything else is left out of the manifest and the readiness check
    /// names it.
    /// </summary>
    public string? FormFactor { get; set; }

    /// <summary>Accessible description of the screenshot.</summary>
    public string? Label { get; set; }
}

public class PwaShortcut
{
    /// <summary>Required. An entry without one is left out of the manifest.</summary>
    public string? Name { get; set; }

    public string? ShortName { get; set; }

    public string? Description { get; set; }

    /// <summary>Required. Written to the manifest as configured, like <c>start_url</c>.</summary>
    public string? Url { get; set; }

    /// <summary>Android wants at least one 96x96 icon, otherwise it shows a generic one.</summary>
    public List<PwaIcon> Icons { get; set; } = new();
}

public class PwaShareTarget
{
    /// <summary>
    /// A path on this site, such as <c>/share</c>: it starts with one slash and has no scheme and
    /// no leading "//" and no fragment. Written as configured, so under a path base include it, the
    /// same as shortcut urls. Anything else leaves the whole share target out of the manifest and
    /// the readiness check names it.
    /// </summary>
    public string? Action { get; set; }

    /// <summary>
    /// "GET" or "POST". Files need POST, and the manifest then declares multipart/form-data. A POST
    /// without files declares application/x-www-form-urlencoded.
    /// </summary>
    public string Method { get; set; } = "GET";

    /// <summary>The query or field names the browser fills in. Each is left out when empty.</summary>
    public PwaShareTargetParams Params { get; set; } = new();

    /// <summary>Files the app accepts. Only written to the manifest when Method is POST.</summary>
    public List<PwaShareTargetFile> Files { get; set; } = new();
}

public class PwaShareTargetParams
{
    public string? Title { get; set; }

    public string? Text { get; set; }

    public string? Url { get; set; }
}

public class PwaShareTargetFile
{
    /// <summary>The form field the files arrive under. Required.</summary>
    public string? Name { get; set; }

    /// <summary>MIME types or extensions, such as <c>image/*</c> or <c>.pdf</c>.</summary>
    public List<string> Accept { get; set; } = new();
}

public class PwaServiceWorkerOptions
{
    /// <summary>Prefixes the cache names, so two apps on one origin cannot collide.</summary>
    public string CachePrefix { get; set; } = "umbraco";

    /// <summary>
    /// Folded into the cache names. Change it on every deploy so the new worker purges the old
    /// build's assets. Left unset, the package uses its own assembly version, which changes on
    /// package upgrade but not on a content deploy.
    /// </summary>
    public string? Version { get; set; }

    /// <summary>Requests under this prefix are treated as live data, not shell.</summary>
    public string ApiPrefix { get; set; } = "/api/";

    /// <summary>
    /// Never cached. The Umbraco backoffice is excluded by default and should stay that way:
    /// a cached backoffice is a stale editing experience and a way to serve one user's data
    /// to another on a shared machine.
    /// </summary>
    /// <remarks>
    /// The same reasoning applies to anything behind a sign-in. Cache Storage is scoped to the
    /// origin and the browser profile, not to the visitor, so a page cached while one person was
    /// signed in is served to whoever uses that browser next.
    ///
    /// Content protected through Umbraco's public access is already handled: see
    /// <see cref="PwaOptions.MarkSignedInResponsesPrivate"/>. If your site gates content in code
    /// or through its own membership, Umbraco does not know those pages are protected and nothing
    /// can infer it, so add their paths here. A prefix is enough:
    /// <c>"SkipPaths": [ "/umbraco/", "/members/", "/account/" ]</c>.
    /// </remarks>
    public List<string> SkipPaths { get; set; } = new() { "/umbraco/" };

    /// <summary>Shown when a navigation fails offline and nothing is cached.</summary>
    public string NavigationFallback { get; set; } = "/";

    /// <summary>Set when the fallback is a page an editor chose, which is then precached with its assets.</summary>
    internal bool PrecacheFallbackAssets { get; set; }

    /// <summary>When the chosen content page last changed. Only a keyed hash of it reaches the worker, so a republish gives new bytes.</summary>
    internal DateTime? NavigationFallbackUpdated { get; set; }

    /// <summary>The key for that hash. Never written to the worker, a log or the settings API.</summary>
    internal string? NavigationFallbackSecret { get; set; }

    /// <summary>False for the first build after a change, so the delayed build that follows gives different bytes.</summary>
    internal bool NavigationFallbackSettled { get; set; } = true;

    /// <summary>
    /// Scripts the generated worker loads with <c>importScripts</c>, first thing, so a site can
    /// add its own handlers (push, sync) without replacing the worker.
    /// </summary>
    /// <remarks>
    /// Only same-origin root-relative paths are accepted: one leading <c>/</c>, not <c>//</c>, and
    /// no quotes, backslashes, whitespace or control characters. Anything else is dropped, and the
    /// readiness check names it. Imported scripts run with the worker's full scope, so list only
    /// scripts you trust.
    /// </remarks>
    public List<string> ImportScripts { get; set; } = new();

    /// <summary>
    /// The "what changed since I last looked" endpoint. Off by default.
    /// </summary>
    public PwaContentSyncOptions ContentSync { get; set; } = new();
}

/// <summary>
/// Lets a browser ask which published pages changed since it last asked, at
/// <c>GET /umbraco/pwa/api/changes</c>. Off by default.
/// </summary>
/// <remarks>
/// The answer is a list of public page paths and an opaque mark to send back next time. It never
/// includes protected, unpublished or trashed content, and carries no publish times. The generated
/// service worker has the periodic sync handler that calls it, and the client script registers that
/// sync once the worker is registered, in an installed app whose browser grants periodic background
/// sync. The browser decides when it fires. With this off the client removes a registration an
/// earlier configuration left.
/// </remarks>
public class PwaContentSyncOptions
{
    /// <summary>
    /// Turns the endpoint on, and with it the recording of publishes it answers from. When off the
    /// endpoint answers 404 and nothing is recorded.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The shortest interval, in hours, a browser should wait between asking. It is advice for the
    /// client and the server does not enforce it: the request limit is
    /// <see cref="MaxRequestsPerMinute"/>.
    /// </summary>
    public int MinIntervalHours { get; set; } = 24;

    /// <summary>
    /// The most page paths one answer lists, clamped to 1 to 50. When more changed, the oldest are
    /// listed and the answer says it was truncated: call again with its mark for the rest. At most
    /// three times this many rows are read per request.
    /// </summary>
    public int MaxPages { get; set; } = 20;

    /// <summary>
    /// The most requests one caller can make to the endpoint per minute before it answers 429. The
    /// caller is the address, or the /64 prefix for IPv6, and is never stored. Zero turns the limit
    /// off.
    /// </summary>
    public int MaxRequestsPerMinute { get; set; } = 30;
}
