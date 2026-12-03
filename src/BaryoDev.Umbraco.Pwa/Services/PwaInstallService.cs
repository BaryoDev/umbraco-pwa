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
    async Task<PwaInstallFunnel> GetInstallFunnelAsync(CancellationToken ct = default)
    {
        var all = await GetAllAsync(installedOnly: false, ct);
        var funnel = PwaFunnel.Count(all.Select(r => (r.Platform, r.PromptEligibleAt, r.PromptShownAt, r.PromptOutcome, r.DismissCount)));
        funnel.Enabled = true;
        return funnel;
    }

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
    private static readonly string[] KnownDisplayModes =
        ["standalone", "minimal-ui", "fullscreen", "browser"];

    // Platform is sniffed from the user agent by the client, so anything can arrive here.
    // Anything unrecognised becomes "other" rather than being stored verbatim: the dashboard
    // groups by this column, and one crafted value would otherwise show up as a "platform".
    private static readonly string[] KnownPlatforms =
        ["ios", "android", "windows", "macos", "linux", "other"];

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

        using var scope = _scopeProvider.CreateScope();
        var db = scope.Database;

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
            "installed = CASE WHEN @installed = 1 THEN 1 ELSE installed END, " +
            "installedAt = CASE WHEN @installed = 1 AND installed = 0 THEN @now ELSE installedAt END " +
            "WHERE deviceId = @deviceId",
            new { displayMode, platform = Platform(report.Platform), now, installed, deviceId, shellVersion, shellUpdatedAt, promptEligibleAt, promptShownAt, promptOutcome, dismissCount });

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
    };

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
