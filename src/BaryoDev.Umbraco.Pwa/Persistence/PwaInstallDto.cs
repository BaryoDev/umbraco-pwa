using NPoco;
using Umbraco.Cms.Infrastructure.Persistence.DatabaseAnnotations;

namespace BaryoDev.Umbraco.Pwa.Persistence;

/// <summary>
/// One row per browser that has run the site, keyed by a client-generated
/// <see cref="DeviceId"/>. Repeat launches from the same browser bump <see cref="LastSeenAt"/>
/// and <see cref="LaunchCount"/> rather than adding rows.
/// </summary>
/// <remarks>
/// There is deliberately no visitor identifier here beyond the device id the browser generates
/// for itself, and no IP address. The table answers "how many people installed this, on what",
/// which is the question a site owner has, without becoming a record of who visited.
/// </remarks>
[TableName(TableName)]
[PrimaryKey(nameof(Id), AutoIncrement = true)]
[ExplicitColumns]
internal class PwaInstallDto
{
    internal const string TableName = "BaryoDevPwaInstall";

    [PrimaryKeyColumn(AutoIncrement = true)]
    [Column("id")]
    public int Id { get; set; }

    /// <summary>Stable per-browser id from localStorage. The dedup key.</summary>
    [Column("deviceId")]
    [Length(100)]
    [Index(IndexTypes.UniqueNonClustered, Name = "IX_BaryoDevPwaInstall_deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>ios | android | windows | macos | linux | other.</summary>
    [Column("platform")]
    [Length(32)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? Platform { get; set; }

    /// <summary>standalone | minimal-ui | fullscreen | browser, at the last report.</summary>
    [Column("displayMode")]
    [Length(32)]
    public string DisplayMode { get; set; } = "browser";

    /// <summary>True once this browser has run the site as an installed app at least once.</summary>
    [Column("installed")]
    public bool Installed { get; set; }

    [Column("firstSeenAt")]
    public DateTime FirstSeenAt { get; set; }

    [Column("lastSeenAt")]
    [Index(IndexTypes.NonClustered, Name = "IX_BaryoDevPwaInstall_lastSeenAt")]
    public DateTime LastSeenAt { get; set; }

    /// <summary>When this browser was first seen installed. Null if only ever seen in a tab.</summary>
    [Column("installedAt")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? InstalledAt { get; set; }

    /// <summary>Counts reported page loads. The column name is kept for compatibility.</summary>
    [Column("launchCount")]
    public int LaunchCount { get; set; }

    /// <summary>Generated hash of the service worker this browser last reported running.</summary>
    [Column("shellVersion")]
    [Length(16)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? ShellVersion { get; set; }

    /// <summary>When that worker activated on the browser, UTC.</summary>
    [Column("shellUpdatedAt")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? ShellUpdatedAt { get; set; }

    /// <summary>When beforeinstallprompt first fired on the browser, UTC. Earliest value wins.</summary>
    [Column("promptEligibleAt")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? PromptEligibleAt { get; set; }

    /// <summary>When the page last called prompt(), UTC.</summary>
    [Column("promptShownAt")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? PromptShownAt { get; set; }

    /// <summary>accepted | dismissed, from the last userChoice.</summary>
    [Column("promptOutcome")]
    [Length(16)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? PromptOutcome { get; set; }

    /// <summary>Dismissals of the install dialogue. Never decreases.</summary>
    [Column("dismissCount")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public int? DismissCount { get; set; }

    /// <summary>The month the offline counters cover, yyyy-MM (UTC).</summary>
    [Column("offlineMonth")]
    [Length(7)]
    [NullSetting(NullSetting = NullSettings.Null)]
    public string? OfflineMonth { get; set; }

    /// <summary>Navigations answered from the cache because the network failed, in that month.</summary>
    [Column("offlineLaunches")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public int? OfflineLaunches { get; set; }

    /// <summary>Requests answered from the cache without reaching the origin, in that month.</summary>
    [Column("cacheServedCount")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public int? CacheServedCount { get; set; }

    /// <summary>UTC midnight of the install day, for devices that entered the active-day cohort.</summary>
    [Column("activeDayBase")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? ActiveDayBase { get; set; }

    /// <summary>Bit N set: the app was launched N days after activeDayBase. Bits 1 to 62 only.</summary>
    [Column("activeDayMask")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public long? ActiveDayMask { get; set; }

    /// <summary>Time of the last app launch, UTC. Null outside the cohort.</summary>
    [Column("lastLaunchAt")]
    [NullSetting(NullSetting = NullSettings.Null)]
    public DateTime? LastLaunchAt { get; set; }
}
