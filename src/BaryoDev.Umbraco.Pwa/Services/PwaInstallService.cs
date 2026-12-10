using System.Globalization;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Persistence;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Infrastructure.Scoping;
using Umbraco.Extensions;

namespace BaryoDev.Umbraco.Pwa.Services;

public interface IPwaInstallService
{
    /// <summary>Record a launch. Creates the row on first sight, updates it thereafter.</summary>
    Task ReportAsync(PwaReportRequest report, CancellationToken ct = default);

    /// <summary>Tracked browsers, most recently seen first.</summary>
    Task<IReadOnlyList<PwaInstallModel>> GetAllAsync(bool installedOnly, CancellationToken ct = default);

    /// <summary>One page of tracked browsers in the same order as <see cref="GetAllAsync"/>, with the total row count.</summary>
    /// <remarks>
    /// The default body keeps implementations written before this member compiling: it reads every row
    /// and pages in memory. <see cref="PwaInstallService"/> pages in SQL.
    /// </remarks>
    async Task<PwaInstallPage> GetPageAsync(int skip, int take, bool installedOnly, CancellationToken ct = default)
    {
        var all = await GetAllAsync(installedOnly, ct);
        return new PwaInstallPage { Items = all.Skip(skip).Take(take).ToList(), Total = all.Count, Skip = skip, Take = take };
    }

    Task<PwaInstallSummary> GetSummaryAsync(CancellationToken ct = default);

    /// <summary>
    /// Installed devices grouped by the service worker version they last reported, most devices
    /// first. Devices that never reported one are grouped under a null version.
    /// </summary>
    /// <remarks>
    /// The default body keeps implementations written before this member compiling: it groups the
    /// installed rows from <see cref="GetAllAsync"/> by their shell version and activation time.
    /// <see cref="PwaInstallService"/> selects only those two columns.
    /// </remarks>
    async Task<IReadOnlyList<PwaShellShare>> GetShellSpreadAsync(CancellationToken ct = default)
    {
        var all = await GetAllAsync(installedOnly: true, ct);
        return PwaShellSpread.Group(all.Select(d => (d.ShellVersion, PwaShellSpread.ToUtc(d.ShellUpdatedAt))));
    }

    /// <summary>
    /// Funnel totals: eligible, prompted, dismissed, accepted, and the devices that have no install
    /// prompt API at all. <c>Enabled</c> is false when TrackInstallFunnel is off, and then nothing is counted.
    /// </summary>
    /// <remarks>
    /// The default body keeps implementations written before this member compiling: it counts the
    /// rows from <see cref="GetAllAsync"/>. <see cref="PwaInstallService"/> selects only the funnel columns.
    /// </remarks>
    // An implementation written before the funnel cannot know whether TrackInstallFunnel is on, so
    // it reports the funnel as off rather than counting rows it never recorded.
    Task<PwaInstallFunnel> GetInstallFunnelAsync(CancellationToken ct = default)
        => Task.FromResult(new PwaInstallFunnel { Enabled = false });

    /// <summary>
    /// Offline launches and cache-served requests for one calendar month (yyyy-MM, UTC; null means
    /// the current month), totalled and split by platform. <c>Enabled</c> is false when
    /// TrackOfflineUse is off.
    /// </summary>
    /// <remarks>
    /// The default body keeps implementations written before this member compiling. Such an
    /// implementation never recorded the counters, so it reports the feature as off.
    /// </remarks>
    Task<PwaOfflineUse> GetOfflineUseAsync(string? month = null, CancellationToken ct = default)
        => Task.FromResult(new PwaOfflineUse { Enabled = false, Month = month ?? PwaOfflineMonth.Current() });

    /// <summary>
    /// Day 7 and day 30 retention of devices first seen installed while TrackActiveDays was on.
    /// <c>Enabled</c> is false when TrackActiveDays is off.
    /// </summary>
    /// <remarks>
    /// The default body keeps implementations written before this member compiling. Such an
    /// implementation never recorded active days, so it reports the feature as off.
    /// </remarks>
    Task<PwaRetention> GetRetentionAsync(CancellationToken ct = default)
        => Task.FromResult(new PwaRetention { Enabled = false });

    /// <summary>
    /// Installs per week for the last <paramref name="weeks"/> weeks (clamped to 1..52), oldest first,
    /// including weeks with no installs. Weeks start on Monday at 00:00 UTC.
    /// </summary>
    /// <remarks>
    /// The default body keeps implementations written before this member compiling: it buckets the
    /// installed rows from <see cref="GetAllAsync"/>. <see cref="PwaInstallService"/> selects only the
    /// install dates.
    /// </remarks>
    async Task<IReadOnlyList<PwaInstallWeek>> GetWeeklyInstallsAsync(int weeks = 12, CancellationToken ct = default)
    {
        var all = await GetAllAsync(installedOnly: true, ct);
        return PwaInstallWeeks.Bucket(all.Where(r => r.InstalledAt.HasValue).Select(r => r.InstalledAt!.Value), weeks, DateTime.UtcNow);
    }
}

internal static class PwaShellSpread
{
    /// <summary>Stored times are UTC. A value read back as Unspecified is treated as UTC, as the write path does.</summary>
    public static DateTime? ToUtc(DateTime? value)
    {
        if (value is null) return null;
        return value.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
            : value.Value.ToUniversalTime();
    }

    public static IReadOnlyList<PwaShellShare> Group(IEnumerable<(string? Version, DateTime? UpdatedAt)> devices)
    {
        var list = devices.ToList();
        if (list.Count == 0) return [];

        return list
            .GroupBy(d => d.Version)
            .Select(g => new PwaShellShare
            {
                ShellVersion = g.Key,
                Devices = g.Count(),
                Percent = Math.Round(g.Count() * 100.0 / list.Count, 1),
                ActivatedAt = g.Where(d => d.UpdatedAt.HasValue).Select(d => d.UpdatedAt).Min(),
            })
            .OrderByDescending(s => s.Devices)
            .ThenBy(s => s.ShellVersion is null)
            .ThenBy(s => s.ShellVersion, StringComparer.Ordinal)
            .ToList();
    }
}

internal static class PwaOfflineMonth
{
    /// <summary>The most either counter may hold. Larger reported values are clamped to this.</summary>
    public const int MaxCount = 10_000_000;

    public static string Current() => DateTime.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>
    /// A month in the form yyyy-MM, not before 2015 and not after the current month. The next month
    /// is accepted only within 24 hours of its start (clock skew), because a stored future month
    /// would make every real report older and ignored. Else null.
    /// </summary>
    public static string? Valid(string? value, DateTime? nowUtc = null)
    {
        if (value is null || value.Length != 7) return null;
        if (!DateTime.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return null;
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var next = new DateTime(now.Year, now.Month, 1).AddMonths(1);
        var latest = now >= next.AddHours(-24) ? next : next.AddMonths(-1);
        return parsed < new DateTime(2015, 1, 1) || parsed > latest ? null : value;
    }

    public static IReadOnlyList<PwaOfflinePlatform> ByPlatform(
        IEnumerable<(string? Platform, int? Launches, int? Served)> devices) =>
        devices
            .GroupBy(d => string.IsNullOrWhiteSpace(d.Platform) ? "other" : d.Platform!)
            .Select(g => new PwaOfflinePlatform
            {
                Platform = g.Key,
                OfflineLaunches = g.Sum(d => (long)(d.Launches ?? 0)),
                CacheServed = g.Sum(d => (long)(d.Served ?? 0)),
            })
            .OrderByDescending(p => p.CacheServed)
            .ThenByDescending(p => p.OfflineLaunches)
            .ThenBy(p => p.Platform, StringComparer.Ordinal)
            .ToList();
}

internal static class PwaFunnel
{
    /// <summary>
    /// A device that never fired beforeinstallprompt is not eligible and is not ineligible either:
    /// it is outside the funnel. Every such device is counted separately.
    /// </summary>
    public static PwaInstallFunnel Count(
        IEnumerable<(string? Platform, DateTime? EligibleAt, DateTime? ShownAt, string? Outcome, int? DismissCount)> devices)
    {
        var funnel = new PwaInstallFunnel();
        foreach (var d in devices)
        {
            if (d.EligibleAt is null)
            {
                funnel.DevicesWithoutPromptApi++;
                continue;
            }

            funnel.Eligible++;
            var dismissed = d.DismissCount > 0 || d.Outcome == "dismissed";
            var accepted = d.Outcome == "accepted";
            // Any trace of a prompt counts as prompted, so the later steps are always subsets of it.
            if (d.ShownAt is not null || dismissed || accepted) funnel.Prompted++;
            if (dismissed) funnel.Dismissed++;
            if (accepted) funnel.Accepted++;
        }

        return funnel;
    }
}

internal static class PwaActiveDays
{
    /// <summary>Bits 1 to 62 are used. Bit 63 never is, so the stored value is never negative.</summary>
    public const int MaxDay = 62;

    /// <summary>The bit for an app launch today, or null for the install day and days past the mask.</summary>
    public static long? Bit(DateTime? activeDayBase, DateTime nowUtc)
    {
        if (activeDayBase is null) return null;
        var day = (int)(Date(nowUtc) - Date(activeDayBase)).TotalDays;
        return day is >= 1 and <= MaxDay ? 1L << day : null;
    }

    private static DateTime Date(DateTime? value) => PwaShellSpread.ToUtc(value)!.Value.Date;

    public static PwaRetention Compute(
        IEnumerable<(DateTime? Base, long? Mask, DateTime? LastLaunchAt)> cohort, DateTime nowUtc)
    {
        var today = Date(nowUtc);
        var devices = cohort.Where(d => d.Base is not null).ToList();

        PwaRetentionDay Day(int n)
        {
            var eligible = devices.Where(d => Date(d.Base) <= today.AddDays(-n)).ToList();
            var retained = eligible.Count(d =>
                ((d.Mask ?? 0) >> n) != 0
                || (d.LastLaunchAt is not null && (Date(d.LastLaunchAt) - Date(d.Base)).TotalDays >= n));
            return new PwaRetentionDay { Day = n, Eligible = eligible.Count, Retained = retained };
        }

        // Bits 1 to 29: the days after install and before day 30.
        const long first30 = ((1L << 30) - 1) & ~1L;
        var counts = devices
            .Where(d => Date(d.Base) <= today.AddDays(-30))
            .Select(d => System.Numerics.BitOperations.PopCount((ulong)((d.Mask ?? 0) & first30)))
            .OrderBy(c => c)
            .ToList();

        double? median = null;
        if (counts.Count > 0)
        {
            var mid = counts.Count / 2;
            median = counts.Count % 2 == 1 ? counts[mid] : (counts[mid - 1] + counts[mid]) / 2.0;
        }

        return new PwaRetention
        {
            Enabled = true,
            Cohort = devices.Count,
            Day7 = Day(7),
            Day30 = Day(30),
            MedianActiveDaysFirst30 = median,
        };
    }
}

internal static class PwaInstallWeeks
{
    public static DateTime FirstWeekStart(int weeks, DateTime nowUtc)
    {
        var today = nowUtc.Date;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        return monday.AddDays(-7 * (Math.Clamp(weeks, 1, 52) - 1));
    }

    public static IReadOnlyList<PwaInstallWeek> Bucket(IEnumerable<DateTime> installedAt, int weeks, DateTime nowUtc)
    {
        weeks = Math.Clamp(weeks, 1, 52);
        var first = FirstWeekStart(weeks, nowUtc);
        var counts = new int[weeks];
        foreach (var at in installedAt)
        {
            var index = (int)Math.Floor((at - first).TotalDays / 7);
            if (index >= 0 && index < weeks) counts[index]++;
        }

        return Enumerable.Range(0, weeks)
            .Select(i => new PwaInstallWeek { WeekStart = DateOnly.FromDateTime(first.AddDays(7 * i)), Count = counts[i] })
            .ToList();
    }
}

internal class PwaInstallService : IPwaInstallService
{
    internal static readonly string[] KnownDisplayModes =
        ["standalone", "minimal-ui", "fullscreen", "browser"];

    // Platform is sniffed from the user agent by the client, so anything can arrive here.
    // Anything unrecognised becomes "other" rather than being stored verbatim: the dashboard
    // groups by this column, and one crafted value would otherwise show up as a "platform".
    private static readonly string[] KnownPlatforms =
        ["ios", "android", "windows", "macos", "linux", "other"];

    // The report that marks a device installed for the first time, with the switch on.
    private const string Enters =
        "(@trackActiveDays = 1 AND @installed = 1 AND installed = 0 AND activeDayBase IS NULL)";

    private readonly IScopeProvider _scopeProvider;
    private readonly IOptionsMonitor<PwaOptions> _options;

    public PwaInstallService(IScopeProvider scopeProvider, IOptionsMonitor<PwaOptions> options)
    {
        _scopeProvider = scopeProvider;
        _options = options;
    }

    public async Task ReportAsync(PwaReportRequest report, CancellationToken ct = default)
    {
        var options = _options.CurrentValue;
        if (!options.TrackInstalls) return;

        // The body is public input, so nothing from it reaches the database unvalidated.
        var deviceId = Clean(report.DeviceId, 100);
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        // Platform and display mode are checked against a known set. This one used to be truncated
        // and nothing else, which left the dashboard's escaping as the only thing standing between
        // an anonymous caller and script in an administrator's browser. SECURITY.md called both
        // halves load-bearing while only one of them existed for this field.
        if (!IsWellFormedDeviceId(deviceId)) return;

        var shellVersion = ShellVersion(report.ShellVersion);
        var shellUpdatedAt = shellVersion is null ? null : ShellUpdatedAt(report.ShellUpdatedAt);

        // Funnel fields are read only with the switch on. Off, a client that sends them changes nothing.
        var funnel = options.TrackInstallFunnel;
        var promptEligibleAt = funnel ? FunnelTime(report.PromptEligibleAt) : null;
        var promptShownAt = funnel ? FunnelTime(report.PromptShownAt) : null;
        var promptOutcome = funnel ? PromptOutcome(report.PromptOutcome) : null;
        var dismissCount = funnel ? DismissCount(report.DismissCount) : null;

        // Offline counters are read only with the switch on, and only as a complete set: a month
        // with a missing or negative count is dropped whole rather than half stored.
        var (offlineMonth, offlineLaunches, cacheServed) = options.TrackOfflineUse
            ? OfflineCounters(report)
            : (null, null, null);

        // A funnel-only report is not a page load: it leaves launchCount, lastSeenAt, displayMode and
        // platform alone. With the funnel off it has nothing to store.
        var funnelOnly = report.FunnelOnly;
        if (funnelOnly && !funnel) return;

        var displayMode = KnownDisplayModes.Contains(report.DisplayMode) ? report.DisplayMode : "browser";
        // A browser in F11 full screen also reports "fullscreen", so it only counts when the
        // manifest asks for it, as the client script does.
        var fullscreenIsInstall = string.Equals(options.Manifest.Display, "fullscreen", StringComparison.Ordinal);
        var installed = report.Installed
            || displayMode is "standalone"
            || (displayMode is "fullscreen" && fullscreenIsInstall);

        if (options.TrackInstalledOnly && !installed) return;

        var now = DateTime.UtcNow;
        var today = now.Date;

        // A launch of the app itself. A browser-mode visit by an installed device is not one: the
        // display mode decides, never the stored installed flag.
        var trackActiveDays = options.TrackActiveDays;
        var appLaunch = trackActiveDays
            && !funnelOnly
            && !report.InstallEvent
            && (displayMode is "standalone" or "minimal-ui"
                || (displayMode is "fullscreen" && fullscreenIsInstall));

        using var scope = _scopeProvider.CreateScope();
        var db = scope.Database;

        // The base never changes once set, so a read that races another report is safe.
        long? activeDayBit = null;
        if (appLaunch)
        {
            var baseSql = scope.SqlContext.Sql()
                .Select<PwaInstallDto>(x => x.ActiveDayBase)
                .From<PwaInstallDto>()
                .Where<PwaInstallDto>(x => x.DeviceId == deviceId);
            var existing = db.Fetch<PwaInstallDto>(baseSql).FirstOrDefault();
            activeDayBit = PwaActiveDays.Bit(existing?.ActiveDayBase, now);
        }

        var entersOnInsert = trackActiveDays && installed;

        // Umbraco's helper retries the update/insert sequence around the unique constraint in a
        // provider-independent way. The custom update keeps launch increments atomic when two
        // application processes report the same first-seen device concurrently.
        db.InsertOrUpdate(
            new PwaInstallDto
            {
                DeviceId = deviceId,
                Platform = Platform(report.Platform),
                DisplayMode = displayMode,
                Installed = installed,
                FirstSeenAt = now,
                LastSeenAt = now,
                InstalledAt = installed ? now : null,
                LaunchCount = funnelOnly ? 0 : 1,
                ShellVersion = shellVersion,
                ShellUpdatedAt = shellUpdatedAt,
                PromptEligibleAt = promptEligibleAt,
                PromptShownAt = promptShownAt,
                PromptOutcome = promptOutcome,
                DismissCount = dismissCount,
                OfflineMonth = offlineMonth,
                OfflineLaunches = offlineLaunches,
                CacheServedCount = cacheServed,
                ActiveDayBase = entersOnInsert ? today : null,
                ActiveDayMask = entersOnInsert ? 0 : null,
                LastLaunchAt = entersOnInsert && appLaunch ? now : null,
            },
            (funnelOnly
                ? "SET "
                : "SET displayMode = @displayMode, platform = @platform, " +
                  "lastSeenAt = @now, launchCount = launchCount + 1, ") +
            "shellVersion = COALESCE(@shellVersion, shellVersion), " +
            "shellUpdatedAt = CASE WHEN @shellVersion IS NULL THEN shellUpdatedAt " +
            "WHEN @shellUpdatedAt IS NULL AND shellVersion = @shellVersion THEN shellUpdatedAt " +
            "ELSE @shellUpdatedAt END, " +
            "promptEligibleAt = CASE WHEN @promptEligibleAt IS NULL THEN promptEligibleAt " +
            "WHEN promptEligibleAt IS NULL OR @promptEligibleAt < promptEligibleAt THEN @promptEligibleAt " +
            "ELSE promptEligibleAt END, " +
            "promptShownAt = CASE WHEN @promptShownAt IS NULL THEN promptShownAt " +
            "WHEN promptShownAt IS NULL OR @promptShownAt > promptShownAt THEN @promptShownAt " +
            "ELSE promptShownAt END, " +
            "promptOutcome = CASE WHEN @promptOutcome IS NULL THEN promptOutcome " +
            "WHEN promptOutcome = 'accepted' THEN promptOutcome " +
            "ELSE @promptOutcome END, " +
            "dismissCount = CASE WHEN @dismissCount IS NULL THEN dismissCount " +
            "WHEN dismissCount IS NULL OR @dismissCount > dismissCount THEN @dismissCount " +
            "ELSE dismissCount END, " +
            // Same month keeps the larger value, a newer month replaces, an older month is ignored.
            // offlineMonth is assigned last so engines that read updated values left to right agree.
            "offlineLaunches = CASE WHEN @offlineMonth IS NULL THEN offlineLaunches " +
            "WHEN offlineMonth IS NULL OR @offlineMonth > offlineMonth THEN @offlineLaunches " +
            "WHEN @offlineMonth = offlineMonth AND @offlineLaunches > COALESCE(offlineLaunches, 0) THEN @offlineLaunches " +
            "ELSE offlineLaunches END, " +
            "cacheServedCount = CASE WHEN @offlineMonth IS NULL THEN cacheServedCount " +
            "WHEN offlineMonth IS NULL OR @offlineMonth > offlineMonth THEN @cacheServed " +
            "WHEN @offlineMonth = offlineMonth AND @cacheServed > COALESCE(cacheServedCount, 0) THEN @cacheServed " +
            "ELSE cacheServedCount END, " +
            "offlineMonth = CASE WHEN @offlineMonth IS NULL THEN offlineMonth " +
            "WHEN offlineMonth IS NULL OR @offlineMonth > offlineMonth THEN @offlineMonth " +
            "ELSE offlineMonth END, " +
            "activeDayMask = CASE WHEN @activeDayBit IS NOT NULL THEN COALESCE(activeDayMask, 0) | @activeDayBit " +
            "WHEN " + Enters + " THEN 0 ELSE activeDayMask END, " +
            "lastLaunchAt = CASE WHEN @appLaunch = 1 AND (activeDayBase IS NOT NULL OR " + Enters + ") THEN @now " +
            "ELSE lastLaunchAt END, " +
            "activeDayBase = CASE WHEN " + Enters + " THEN @today ELSE activeDayBase END, " +
            "installed = CASE WHEN @installed = 1 THEN 1 ELSE installed END, " +
            "installedAt = CASE WHEN @installed = 1 AND installed = 0 THEN @now ELSE installedAt END " +
            "WHERE deviceId = @deviceId",
            new { displayMode, platform = Platform(report.Platform), now, installed, deviceId, shellVersion, shellUpdatedAt, promptEligibleAt, promptShownAt, promptOutcome, dismissCount, offlineMonth, offlineLaunches, cacheServed, today, trackActiveDays, appLaunch, activeDayBit });

        scope.Complete();
    }

    public Task<IReadOnlyList<PwaInstallModel>> GetAllAsync(bool installedOnly, CancellationToken ct = default)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);

        var sql = scope.SqlContext.Sql().Select<PwaInstallDto>().From<PwaInstallDto>();
        if (installedOnly) sql = sql.Where<PwaInstallDto>(x => x.Installed);
        sql = sql.OrderByDescending<PwaInstallDto>(x => x.LastSeenAt).OrderBy<PwaInstallDto>(x => x.DeviceId);

        IReadOnlyList<PwaInstallModel> rows = scope.Database
            .Fetch<PwaInstallDto>(sql)
            .Select(Map)
            .ToList();

        return Task.FromResult(rows);
    }

    public Task<PwaInstallPage> GetPageAsync(int skip, int take, bool installedOnly, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);

        using var scope = _scopeProvider.CreateScope(autoComplete: true);

        var sql = scope.SqlContext.Sql().Select<PwaInstallDto>().From<PwaInstallDto>();
        var count = scope.SqlContext.Sql().SelectCount().From<PwaInstallDto>();
        if (installedOnly)
        {
            sql = sql.Where<PwaInstallDto>(x => x.Installed);
            count = count.Where<PwaInstallDto>(x => x.Installed);
        }

        // DeviceId breaks ties so rows sharing a lastSeenAt cannot swap between pages.
        sql = sql.OrderByDescending<PwaInstallDto>(x => x.LastSeenAt)
            .OrderBy<PwaInstallDto>(x => x.DeviceId);

        var db = scope.Database;
        var items = db.SkipTake<PwaInstallDto>(skip, take, sql).Select(Map).ToList();

        return Task.FromResult(new PwaInstallPage
        {
            Items = items,
            Total = db.ExecuteScalar<int>(count),
            Skip = skip,
            Take = take,
        });
    }

    public Task<PwaInstallSummary> GetSummaryAsync(CancellationToken ct = default)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        var db = scope.Database;
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var all = db.ExecuteScalar<int>($"SELECT COUNT(*) FROM {PwaInstallDto.TableName}");
        var installed = db.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM {PwaInstallDto.TableName} WHERE installed = 1");
        var active = db.ExecuteScalar<int>(
            scope.SqlContext.Sql()
                .SelectCount()
                .From<PwaInstallDto>()
                .Where<PwaInstallDto>(x => x.Installed && x.LastSeenAt >= cutoff));
        var byPlatform = db.Fetch<dynamic>(
                scope.SqlContext.Sql()
                    .Select("COALESCE(NULLIF(TRIM(platform), ''), 'other') AS platform, COUNT(*) AS count")
                    .From<PwaInstallDto>()
                    .Where<PwaInstallDto>(x => x.Installed)
                    .GroupBy("COALESCE(NULLIF(TRIM(platform), ''), 'other')")
                    .OrderByDescending("count"))
            .ToDictionary(
                x => string.IsNullOrWhiteSpace((string?)x.platform) ? "other" : (string)x.platform,
                x => (int)x.count);

        return Task.FromResult(new PwaInstallSummary
        {
            TotalDevices = all,
            Installed = installed,
            ActiveLast30Days = active,
            ByPlatform = byPlatform,
        });
    }

    public Task<IReadOnlyList<PwaShellShare>> GetShellSpreadAsync(CancellationToken ct = default)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        var sql = scope.SqlContext.Sql()
            .Select<PwaInstallDto>(x => x.ShellVersion, x => x.ShellUpdatedAt)
            .From<PwaInstallDto>()
            .Where<PwaInstallDto>(x => x.Installed);

        var devices = scope.Database.Fetch<PwaInstallDto>(sql)
            .Select(d => (d.ShellVersion, PwaShellSpread.ToUtc(d.ShellUpdatedAt)));

        return Task.FromResult(PwaShellSpread.Group(devices));
    }

    public Task<PwaInstallFunnel> GetInstallFunnelAsync(CancellationToken ct = default)
    {
        var options = _options.CurrentValue;
        var enabled = options.TrackInstalls && options.TrackInstallFunnel;
        if (!enabled) return Task.FromResult(new PwaInstallFunnel { InstalledOnly = options.TrackInstalledOnly });

        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        var sql = scope.SqlContext.Sql()
            .Select<PwaInstallDto>(x => x.Platform, x => x.PromptEligibleAt, x => x.PromptShownAt, x => x.PromptOutcome, x => x.DismissCount)
            .From<PwaInstallDto>();

        var devices = scope.Database.Fetch<PwaInstallDto>(sql)
            .Select(d => (d.Platform, d.PromptEligibleAt, d.PromptShownAt, d.PromptOutcome, d.DismissCount));

        var funnel = PwaFunnel.Count(devices);
        funnel.Enabled = true;
        funnel.InstalledOnly = options.TrackInstalledOnly;
        return Task.FromResult(funnel);
    }

    public Task<PwaRetention> GetRetentionAsync(CancellationToken ct = default)
    {
        var options = _options.CurrentValue;
        if (!options.TrackInstalls || !options.TrackActiveDays) return Task.FromResult(new PwaRetention { Enabled = false });

        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        var sql = scope.SqlContext.Sql()
            .Select<PwaInstallDto>(x => x.ActiveDayBase, x => x.ActiveDayMask, x => x.LastLaunchAt)
            .From<PwaInstallDto>()
            .Where<PwaInstallDto>(x => x.Installed && x.ActiveDayBase != null);

        var devices = scope.Database.Fetch<PwaInstallDto>(sql)
            .Select(d => (d.ActiveDayBase, d.ActiveDayMask, d.LastLaunchAt));

        return Task.FromResult(PwaActiveDays.Compute(devices, DateTime.UtcNow));
    }

    public Task<PwaOfflineUse> GetOfflineUseAsync(string? month = null, CancellationToken ct = default)
    {
        var options = _options.CurrentValue;
        var wanted = month is null ? PwaOfflineMonth.Current() : PwaOfflineMonth.Valid(month);
        if (wanted is null) throw new ArgumentException("month must be yyyy-MM.", nameof(month));

        var result = new PwaOfflineUse { Month = wanted };
        if (!options.TrackInstalls || !options.TrackOfflineUse) return Task.FromResult(result);

        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        var sql = scope.SqlContext.Sql()
            .Select<PwaInstallDto>(x => x.Platform, x => x.OfflineLaunches, x => x.CacheServedCount)
            .From<PwaInstallDto>()
            .Where<PwaInstallDto>(x => x.OfflineMonth == wanted);

        var devices = scope.Database.Fetch<PwaInstallDto>(sql)
            .Select(d => (d.Platform, d.OfflineLaunches, d.CacheServedCount))
            .ToList();

        result.Enabled = true;
        result.Devices = devices.Count;
        result.OfflineLaunches = devices.Sum(d => (long)(d.OfflineLaunches ?? 0));
        result.CacheServed = devices.Sum(d => (long)(d.CacheServedCount ?? 0));
        result.ByPlatform = PwaOfflineMonth.ByPlatform(devices).ToList();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<PwaInstallWeek>> GetWeeklyInstallsAsync(int weeks = 12, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var since = PwaInstallWeeks.FirstWeekStart(weeks, now);

        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        var sql = scope.SqlContext.Sql()
            .Select<PwaInstallDto>(x => x.InstalledAt)
            .From<PwaInstallDto>()
            .Where<PwaInstallDto>(x => x.Installed && x.InstalledAt >= since);

        var dates = scope.Database.Fetch<DateTime?>(sql)
            .Where(d => d.HasValue)
            .Select(d => d!.Value);

        return Task.FromResult(PwaInstallWeeks.Bucket(dates, weeks, now));
    }

    private static PwaInstallModel Map(PwaInstallDto dto) => new()
    {
        DeviceId = dto.DeviceId,
        Platform = dto.Platform,
        DisplayMode = dto.DisplayMode,
        Installed = dto.Installed,
        FirstSeenAt = dto.FirstSeenAt,
        LastSeenAt = dto.LastSeenAt,
        InstalledAt = dto.InstalledAt,
        LaunchCount = dto.LaunchCount,
        ShellVersion = dto.ShellVersion,
        ShellUpdatedAt = dto.ShellUpdatedAt,
        PromptEligibleAt = dto.PromptEligibleAt,
        PromptShownAt = dto.PromptShownAt,
        PromptOutcome = dto.PromptOutcome,
        DismissCount = dto.DismissCount,
        OfflineMonth = dto.OfflineMonth,
        OfflineLaunches = dto.OfflineLaunches,
        CacheServedCount = dto.CacheServedCount,
    };

    /// <summary>
    /// The month and both counters, or all null. Counts must be present and not negative; a larger
    /// one is clamped to <see cref="PwaOfflineMonth.MaxCount"/>.
    /// </summary>
    internal static (string? Month, int? Launches, int? Served) OfflineCounters(PwaReportRequest report)
    {
        var month = PwaOfflineMonth.Valid(report.OfflineMonth);
        if (month is null || report.OfflineLaunches is not >= 0 || report.CacheServedCount is not >= 0)
        {
            return (null, null, null);
        }

        return (
            month,
            Math.Min(report.OfflineLaunches.Value, PwaOfflineMonth.MaxCount),
            Math.Min(report.CacheServedCount.Value, PwaOfflineMonth.MaxCount));
    }

    /// <summary>A UTC time, same bounds as the shell time.</summary>
    internal static DateTime? FunnelTime(DateTime? value) => ShellUpdatedAt(value);

    /// <summary>accepted or dismissed, nothing else.</summary>
    internal static string? PromptOutcome(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "accepted" or "dismissed" ? v : null;
    }

    /// <summary>A plausible count, 0 to 1000. Anything else is dropped.</summary>
    internal static int? DismissCount(int? value) => value is >= 0 and <= 1000 ? value : null;

    /// <summary>Hex only, up to 16 characters. Anything else is dropped rather than rewritten.</summary>
    internal static string? ShellVersion(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v) || v.Length > 16 || !v.All(char.IsAsciiHexDigit)) return null;
        return v.ToLowerInvariant();
    }

    /// <summary>A UTC time that is not in the future and not absurdly old, else null.</summary>
    internal static DateTime? ShellUpdatedAt(DateTime? value)
    {
        if (value is null) return null;
        var utc = value.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
            : value.Value.ToUniversalTime();
        return utc > DateTime.UtcNow.AddDays(1) || utc < new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            ? null
            : utc;
    }

    private static string Platform(string? value)
    {
        var cleaned = Clean(value, 32)?.ToLowerInvariant();
        return cleaned is not null && KnownPlatforms.Contains(cleaned) ? cleaned : "other";
    }

    /// <summary>
    /// Whether an id looks like something a browser generated, rather than something written.
    /// </summary>
    /// <remarks>
    /// The generated client produces a <c>crypto.randomUUID()</c>, a base36 string, or one
    /// prefixed <c>ephemeral-</c>, so hex, letters, digits and a hyphen cover everything this
    /// package emits. Underscore, dot and colon are allowed on top for other clients implementing
    /// the same contract, base64url in particular. Nothing in that set can open a tag or an
    /// attribute.
    ///
    /// A malformed id drops the report rather than being scrubbed into a different id. There is no
    /// sensible default for an identifier, and storing a rewritten one would silently split a
    /// device's history in two. The endpoint answers 202 either way, which is what it does for
    /// every other reason a report is not stored.
    /// </remarks>
    private static bool IsWellFormedDeviceId(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':'))
            {
                return false;
            }
        }

        return true;
    }

    private static string? Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }
}
