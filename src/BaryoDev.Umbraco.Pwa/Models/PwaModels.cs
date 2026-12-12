namespace BaryoDev.Umbraco.Pwa.Models;

/// <summary>
/// The body posted by the browser. Field-for-field the shape emitted by
/// <c>@baryodev/pwa-kit</c>'s <c>pwaStatus()</c>, so the same client works against this package
/// and against any other backend implementing the contract.
/// </summary>
public class PwaReportRequest
{
    /// <summary>Stable per-browser id from localStorage.</summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>standalone | minimal-ui | fullscreen | browser.</summary>
    public string DisplayMode { get; set; } = "browser";

    /// <summary>ios | android | windows | macos | linux | other.</summary>
    public string? Platform { get; set; }

    /// <summary>True when running as an installed app.</summary>
    public bool Installed { get; set; }

    /// <summary>Generated hash of the service worker the page is controlled by, when known.</summary>
    public string? ShellVersion { get; set; }

    /// <summary>When that worker activated on this browser, UTC, when known.</summary>
    public DateTime? ShellUpdatedAt { get; set; }

    /// <summary>When the browser first fired beforeinstallprompt, UTC. Only read with TrackInstallFunnel on.</summary>
    public DateTime? PromptEligibleAt { get; set; }

    /// <summary>When the page last called prompt(), UTC.</summary>
    public DateTime? PromptShownAt { get; set; }

    /// <summary>accepted | dismissed. Anything else is dropped.</summary>
    public string? PromptOutcome { get; set; }

    /// <summary>How many times the visitor dismissed the browser's install dialogue.</summary>
    public int? DismissCount { get; set; }

    /// <summary>
    /// True for a report that only carries funnel changes. It is not a page load, so the server leaves
    /// the launch count and the launch fields alone.
    /// </summary>
    public bool FunnelOnly { get; set; }

    /// <summary>
    /// True for the report sent when the browser fires appinstalled. It is never an app launch, so
    /// it sets no active day and does not move the last launch time.
    /// </summary>
    public bool InstallEvent { get; set; }

    /// <summary>Month the offline counters cover, yyyy-MM (UTC). Only read with TrackOfflineUse on.</summary>
    public string? OfflineMonth { get; set; }

    /// <summary>Navigations answered from the cache because the network failed, in that month.</summary>
    public int? OfflineLaunches { get; set; }

    /// <summary>Requests answered from the cache without reaching the origin, in that month.</summary>
    public int? CacheServedCount { get; set; }
}

/// <summary>How many installed devices run one service worker version.</summary>
public class PwaShellShare
{
    /// <summary>The worker's generated hash, or null for devices that have not reported one.</summary>
    public string? ShellVersion { get; set; }

    public int Devices { get; set; }

    /// <summary>Share of installed devices, 0 to 100, rounded to one decimal.</summary>
    public double Percent { get; set; }

    /// <summary>The earliest activation time reported for this version. Null when none was.</summary>
    public DateTime? ActivatedAt { get; set; }
}

/// <summary>One tracked browser, as shown in the backoffice dashboard.</summary>
public class PwaInstallModel
{
    public string DeviceId { get; set; } = string.Empty;
    public string? Platform { get; set; }
    public string DisplayMode { get; set; } = "browser";
    public bool Installed { get; set; }
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public DateTime? InstalledAt { get; set; }
    /// <summary>
    /// How many page loads have reported for this browser. The name is kept for compatibility.
    /// </summary>
    public int LaunchCount { get; set; }

    /// <summary>The service worker version last reported by this browser, if any.</summary>
    public string? ShellVersion { get; set; }

    /// <summary>When that worker activated on this browser, UTC, if reported.</summary>
    public DateTime? ShellUpdatedAt { get; set; }

    public DateTime? PromptEligibleAt { get; set; }
    public DateTime? PromptShownAt { get; set; }
    public string? PromptOutcome { get; set; }
    public int? DismissCount { get; set; }
    public string? OfflineMonth { get; set; }
    public int? OfflineLaunches { get; set; }
    public int? CacheServedCount { get; set; }
}

/// <summary>One page of tracked browsers, most recently seen first.</summary>
public class PwaInstallPage
{
    public List<PwaInstallModel> Items { get; set; } = new();

    /// <summary>Rows matching the filter across all pages.</summary>
    public int Total { get; set; }

    public int Skip { get; set; }
    public int Take { get; set; }
}

/// <summary>Headline numbers for the dashboard, so it does not have to total the rows itself.</summary>
public class PwaInstallSummary
{
    /// <summary>Browsers that have run the site as an installed app at least once.</summary>
    public int Installed { get; set; }

    /// <summary>Browsers seen, installed or not. The denominator for an install rate.</summary>
    public int TotalDevices { get; set; }

    /// <summary>Installed browsers seen within the last 30 days.</summary>
    public int ActiveLast30Days { get; set; }

    /// <summary>Installed-browser counts by platform, highest first.</summary>
    public Dictionary<string, int> ByPlatform { get; set; } = new();
}

/// <summary>Installs recorded in one week. Weeks start on Monday at 00:00 UTC.</summary>
public class PwaInstallWeek
{
    /// <summary>The Monday that starts the week, as a UTC date.</summary>
    public DateOnly WeekStart { get; set; }

    /// <summary>Browsers whose install was first recorded during the week.</summary>
    public int Count { get; set; }
}

/// <summary>
/// Install funnel totals: devices that could install, were shown the prompt, dismissed it, accepted it.
/// </summary>
/// <remarks>
/// Chromium only. Safari and Firefox have no beforeinstallprompt, so those devices never become eligible
/// and are left out of every step, including the denominator. <see cref="DevicesWithoutPromptApi"/> counts
/// them so the gap is visible rather than silent.
/// </remarks>
public class PwaInstallFunnel
{
    /// <summary>False when TrackInstallFunnel (or TrackInstalls) is off.</summary>
    public bool Enabled { get; set; }

    /// <summary>True when TrackInstalledOnly is on, so dismissals are never stored and cannot be counted.</summary>
    public bool InstalledOnly { get; set; }

    /// <summary>Devices whose browser fired beforeinstallprompt.</summary>
    public int Eligible { get; set; }

    /// <summary>Devices where the page called prompt().</summary>
    public int Prompted { get; set; }

    /// <summary>Devices that dismissed the dialogue at least once.</summary>
    public int Dismissed { get; set; }

    /// <summary>Devices whose last outcome was accepted.</summary>
    public int Accepted { get; set; }

    /// <summary>Tracked devices that never fired beforeinstallprompt, on any platform, including every iOS device.</summary>
    public int DevicesWithoutPromptApi { get; set; }
}

/// <summary>Offline use for one calendar month, totalled over the devices that reported that month.</summary>
public class PwaOfflineUse
{
    /// <summary>False when TrackOfflineUse (or TrackInstalls) is off.</summary>
    public bool Enabled { get; set; }

    /// <summary>The month, yyyy-MM (UTC).</summary>
    public string Month { get; set; } = string.Empty;

    public long OfflineLaunches { get; set; }
    public long CacheServed { get; set; }

    /// <summary>Devices that reported counters for this month.</summary>
    public int Devices { get; set; }

    public List<PwaOfflinePlatform> ByPlatform { get; set; } = new();
}

/// <summary>
/// Whether installs stick. The cohort is the installed devices first seen installed while
/// TrackActiveDays was on. Devices installed earlier are not in it.
/// </summary>
public class PwaRetention
{
    /// <summary>False when TrackActiveDays (or TrackInstalls) is off.</summary>
    public bool Enabled { get; set; }

    /// <summary>Installed devices in the cohort.</summary>
    public int Cohort { get; set; }

    public PwaRetentionDay Day7 { get; set; } = new() { Day = 7 };

    public PwaRetentionDay Day30 { get; set; } = new() { Day = 30 };

    /// <summary>
    /// Median number of distinct days with an app launch in days 1 to 29 after install, over the
    /// devices installed at least 30 days ago. Null when there are none.
    /// </summary>
    public double? MedianActiveDaysFirst30 { get; set; }
}

/// <summary>
/// For one N: devices installed at least N days ago, and how many of them opened the app on day N
/// or later.
/// </summary>
public class PwaRetentionDay
{
    public int Day { get; set; }
    public int Eligible { get; set; }
    public int Retained { get; set; }
}

/// <summary>Offline use for one platform in one month.</summary>
public class PwaOfflinePlatform
{
    public string Platform { get; set; } = string.Empty;
    public long OfflineLaunches { get; set; }
    public long CacheServed { get; set; }
}

/// <summary>
/// Whether a browser will actually offer to install this site, and if not, what is stopping it.
/// </summary>
public class PwaReadiness
{
    /// <summary>True when every non-advisory check passes.</summary>
    public bool Installable { get; set; }

    public List<PwaCheck> Checks { get; set; } = new();
}

public class PwaCheck
{
    public string Name { get; set; } = string.Empty;
    public bool Passed { get; set; }

    /// <summary>What was found, or what to do about it.</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>A recommendation rather than a requirement. Does not block installability.</summary>
    public bool Advisory { get; set; }
}

/// <summary>
/// The manifest fields an editor can set. A null or blank field means "use appsettings".
/// </summary>
public class PwaManifestSettings
{
    public string? Name { get; set; }
    public string? ShortName { get; set; }
    public string? Description { get; set; }
    public string? ThemeColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? Display { get; set; }
    public string? StartUrl { get; set; }
    public string? Orientation { get; set; }
}

/// <summary>The content node an editor chose as the offline page.</summary>
public class PwaOfflinePageSettings
{
    /// <summary>The key of a published, public page on this site. Null means the default offline page.</summary>
    public Guid? DocumentKey { get; set; }
}

/// <summary>The chosen offline page, and whether it can be used right now.</summary>
public class PwaOfflinePageView
{
    /// <summary>The stored key. Null when none is stored.</summary>
    public Guid? DocumentKey { get; set; }

    /// <summary>The page name. Null when nothing is stored or the page cannot be found.</summary>
    public string? Name { get; set; }

    /// <summary>The page URL the worker uses. Null when nothing is stored or the page cannot be used.</summary>
    public string? Url { get; set; }

    /// <summary>True when a key is stored and the page is published, public and has a URL on this site.</summary>
    public bool Resolved { get; set; }
}

/// <summary>The media item an editor chose as the one source of the install icons.</summary>
public class PwaIconsSettings
{
    /// <summary>The key of a raster image in the media library. Null means the configured icons.</summary>
    public Guid? MediaKey { get; set; }
}

/// <summary>One icon URL made from the chosen image.</summary>
public class PwaIconFileView
{
    /// <summary>Site-relative URL of the image pipeline. It changes when the image is saved again.</summary>
    public string Src { get; set; } = string.Empty;

    public string Sizes { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    /// <summary><c>any</c> for the manifest icons, <c>apple-touch-icon</c> for the one a layout links to.</summary>
    public string Purpose { get; set; } = string.Empty;
}

/// <summary>The chosen icon image, and whether its icons are in use right now.</summary>
public class PwaIconsView
{
    /// <summary>The stored key. Null when none is stored.</summary>
    public Guid? MediaKey { get; set; }

    /// <summary>The media item name. Null when nothing is stored or the item cannot be found.</summary>
    public string? Name { get; set; }

    /// <summary>True when the image can be used and the manifest lists its icons.</summary>
    public bool Resolved { get; set; }

    /// <summary>Why the image cannot be used. Null when it can, or when none is stored.</summary>
    public string? Problem { get; set; }

    public List<PwaIconFileView> Files { get; set; } = new();
}

/// <summary>The manifest settings in three layers, so an editor can see what each one contributes.</summary>
public class PwaSettingsView
{
    /// <summary>Moves on every save and every reset. Send it back with the next save.</summary>
    public long Revision { get; set; }

    /// <summary>What an editor saved. Null when nothing is saved.</summary>
    public PwaManifestSettings? Stored { get; set; }

    /// <summary>What appsettings alone say.</summary>
    public PwaManifestSettings Config { get; set; } = new();

    /// <summary>What the manifest uses now: the saved fields over appsettings.</summary>
    public PwaManifestSettings Effective { get; set; } = new();

    /// <summary>The chosen offline page, with its name and URL when it can still be used.</summary>
    public PwaOfflinePageView OfflinePage { get; set; } = new();

    /// <summary>The icons made from one media image, when an editor chose one.</summary>
    public PwaIconsView Icons { get; set; } = new();
}

public class PwaSettingsSaveRequest
{
    /// <summary>The revision last read. Required. A save against any other revision is refused.</summary>
    public long? Revision { get; set; }

    /// <summary>The fields to save. Required. An object with every field null clears them all.</summary>
    public PwaManifestSettings? Manifest { get; set; }

    /// <summary>
    /// Optional. Left out or null keeps the stored offline page as it is. An object with a null
    /// <c>documentKey</c> clears it, and a key chooses that page.
    /// </summary>
    public PwaOfflinePageSettings? OfflinePage { get; set; }

    /// <summary>
    /// Optional. Left out or null keeps the stored icon image as it is. An object with a null
    /// <c>mediaKey</c> clears it, and a key is checked before the save is accepted.
    /// </summary>
    public PwaIconsSettings? Icons { get; set; }
}

public class PwaSettingsSaveResult
{
    public long Revision { get; set; }

    /// <summary>Problems the save did not cause and could not fix, or recommendations.</summary>
    public List<string> Warnings { get; set; } = new();
}

public class PwaSettingsRevision
{
    public long Revision { get; set; }
}

public class PwaSettingsError
{
    /// <summary>The field to correct, such as <c>startUrl</c>.</summary>
    public string Field { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
}

public class PwaSettingsErrors
{
    public List<PwaSettingsError> Errors { get; set; } = new();
}
