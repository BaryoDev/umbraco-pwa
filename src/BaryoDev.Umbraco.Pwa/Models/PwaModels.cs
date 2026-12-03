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
