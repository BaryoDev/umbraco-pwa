using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Persistence;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>Active days: the cohort rules, the one-bit-per-day mask, the switch and the retention maths.</summary>
[Collection(UmbracoCollection.Name)]
public class ActiveDaysTests
{
    private static DateTime Today => DateTime.UtcNow.Date;

    private readonly UmbracoSiteFixture _site;

    public ActiveDaysTests(UmbracoSiteFixture site) => _site = site;

    private PwaInstallService Service(bool on = true, Action<PwaOptions>? configure = null)
    {
        var options = new PwaOptions { TrackActiveDays = on };
        configure?.Invoke(options);
        return new(_site.Resolve<IScopeProvider>(), new StaticOptionsMonitor(options));
    }

    private static PwaReportRequest Report(
        string id, string mode = "standalone", bool installed = false, bool funnelOnly = false,
        bool installEvent = false) => new()
    {
        DeviceId = id,
        DisplayMode = mode,
        Platform = "android",
        Installed = installed,
        FunnelOnly = funnelOnly,
        InstallEvent = installEvent,
    };

    private static string NewId() => $"active-{Guid.NewGuid():N}";

    private PwaInstallDto Row(string id)
    {
        using var scope = _site.Resolve<IScopeProvider>().CreateScope(autoComplete: true);
        return scope.Database.Single<PwaInstallDto>($"WHERE deviceId = @0", id);
    }

    // Puts an installed device in the cohort, N days after its install day. DateTime parameters
    // keep the clock out of the SQL text.
    private void Seed(string id, int daysAgo, long? mask = 0)
    {
        using var scope = _site.Resolve<IScopeProvider>().CreateScope();
        scope.Database.Execute(
            $"UPDATE {PwaInstallDto.TableName} SET installed = 1, activeDayBase = @0, activeDayMask = @1, lastLaunchAt = NULL WHERE deviceId = @2",
            Today.AddDays(-daysAgo), mask, id);
        scope.Complete();
    }

    private async Task<string> InstalledDevice(int daysAgo, long? mask = 0)
    {
        var id = NewId();
        var service = Service(on: false);
        await service.ReportAsync(Report(id, "browser"));
        Seed(id, daysAgo, mask);
        return id;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(30)]
    [InlineData(62)]
    public async Task An_app_launch_N_days_after_install_sets_bit_N(int day)
    {
        var id = await InstalledDevice(day);

        await Service().ReportAsync(Report(id));

        var row = Row(id);
        row.ActiveDayMask.ShouldBe(1L << day);
        row.ActiveDayMask!.Value.ShouldBeGreaterThan(0);
        row.LastLaunchAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_install_day_sets_no_bit()
    {
        var id = await InstalledDevice(0);

        await Service().ReportAsync(Report(id));

        Row(id).ActiveDayMask.ShouldBe(0);
    }

    [Theory]
    [InlineData(63)]
    [InlineData(200)]
    public async Task Day_63_or_later_sets_no_bit_and_still_moves_last_launch(int day)
    {
        var id = await InstalledDevice(day, mask: 2);

        await Service().ReportAsync(Report(id));

        var row = Row(id);
        row.ActiveDayMask.ShouldBe(2);
        row.LastLaunchAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Several_launches_on_one_day_leave_the_mask_and_the_other_columns_as_the_first_did()
    {
        var id = await InstalledDevice(5);
        var service = Service();

        await service.ReportAsync(Report(id));
        var first = Row(id);
        await service.ReportAsync(Report(id));
        await service.ReportAsync(Report(id, "minimal-ui"));
        var later = Row(id);

        later.ActiveDayMask.ShouldBe(first.ActiveDayMask);
        later.ActiveDayMask.ShouldBe(1L << 5);
        later.ActiveDayBase.ShouldBe(first.ActiveDayBase);
        // The row's other counters move as they always did. The active-day columns hold no count.
        later.LaunchCount.ShouldBe(first.LaunchCount + 2);
    }

    [Fact]
    public async Task Launches_on_different_days_add_one_bit_each()
    {
        var id = await InstalledDevice(3, mask: 1L << 1);

        await Service().ReportAsync(Report(id));

        Row(id).ActiveDayMask.ShouldBe((1L << 1) | (1L << 3));
    }

    [Fact]
    public async Task An_install_with_the_switch_on_enters_the_cohort_on_insert()
    {
        var id = NewId();

        await Service().ReportAsync(Report(id));

        var row = Row(id);
        row.Installed.ShouldBeTrue();
        PwaShellSpread.ToUtc(row.ActiveDayBase)!.Value.ShouldBe(DateTime.SpecifyKind(Today, DateTimeKind.Utc));
        row.ActiveDayMask.ShouldBe(0);
        row.LastLaunchAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_zero_to_one_update_enters_the_cohort()
    {
        var id = NewId();
        var service = Service();
        await service.ReportAsync(Report(id, "browser"));
        Row(id).ActiveDayBase.ShouldBeNull();

        await service.ReportAsync(Report(id));

        var row = Row(id);
        PwaShellSpread.ToUtc(row.ActiveDayBase)!.Value.ShouldBe(DateTime.SpecifyKind(Today, DateTimeKind.Utc));
        row.ActiveDayMask.ShouldBe(0);
        row.LastLaunchAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task An_install_reported_from_a_tab_enters_without_a_last_launch()
    {
        var id = NewId();

        await Service().ReportAsync(Report(id, "browser", installed: true));

        var row = Row(id);
        row.ActiveDayBase.ShouldNotBeNull();
        row.ActiveDayMask.ShouldBe(0);
        row.LastLaunchAt.ShouldBeNull();
    }

    [Fact]
    public async Task An_install_event_report_from_a_cohort_device_sets_no_bit_and_leaves_last_launch()
    {
        var id = await InstalledDevice(4);

        await Service().ReportAsync(Report(id, installed: true, installEvent: true));

        var row = Row(id);
        row.ActiveDayMask.ShouldBe(0);
        row.LastLaunchAt.ShouldBeNull();
    }

    [Fact]
    public async Task The_same_standalone_report_without_the_install_event_flag_sets_the_bit()
    {
        var id = await InstalledDevice(4);

        await Service().ReportAsync(Report(id, installed: true));

        var row = Row(id);
        row.ActiveDayMask.ShouldBe(1L << 4);
        row.LastLaunchAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task An_install_event_report_still_enters_the_cohort_with_no_last_launch()
    {
        var id = NewId();

        await Service().ReportAsync(Report(id, installed: true, installEvent: true));

        var row = Row(id);
        PwaShellSpread.ToUtc(row.ActiveDayBase)!.Value.ShouldBe(DateTime.SpecifyKind(Today, DateTimeKind.Utc));
        row.ActiveDayMask.ShouldBe(0);
        row.LastLaunchAt.ShouldBeNull();
    }

    [Fact]
    public async Task A_device_installed_before_the_switch_stays_out_of_the_cohort()
    {
        var id = NewId();
        await Service(on: false).ReportAsync(Report(id));

        await Service().ReportAsync(Report(id));
        await Service().ReportAsync(Report(id, installed: true));

        var row = Row(id);
        row.Installed.ShouldBeTrue();
        row.ActiveDayBase.ShouldBeNull();
        row.ActiveDayMask.ShouldBeNull();
        row.LastLaunchAt.ShouldBeNull();
    }

    [Fact]
    public async Task A_browser_visit_by_an_installed_device_sets_no_bit_and_no_last_launch()
    {
        var id = await InstalledDevice(4);

        await Service().ReportAsync(Report(id, "browser"));

        var row = Row(id);
        row.ActiveDayMask.ShouldBe(0);
        row.LastLaunchAt.ShouldBeNull();
    }

    [Fact]
    public async Task Fullscreen_is_an_app_launch_only_when_the_manifest_asks_for_it()
    {
        var id = await InstalledDevice(4);

        await Service().ReportAsync(Report(id, "fullscreen"));
        Row(id).ActiveDayMask.ShouldBe(0);

        await Service(configure: o => o.Manifest.Display = "fullscreen").ReportAsync(Report(id, "fullscreen"));
        Row(id).ActiveDayMask.ShouldBe(1L << 4);
    }

    [Fact]
    public async Task A_funnel_only_report_sets_no_bit_and_no_last_launch()
    {
        var id = await InstalledDevice(4);

        await Service(configure: o => o.TrackInstallFunnel = true).ReportAsync(Report(id, funnelOnly: true));

        var row = Row(id);
        row.ActiveDayMask.ShouldBe(0);
        row.LastLaunchAt.ShouldBeNull();
    }

    [Fact]
    public async Task With_the_switch_off_nothing_is_stored_even_for_a_seeded_cohort_device()
    {
        var id = await InstalledDevice(4, mask: 1L << 2);

        await Service(on: false).ReportAsync(Report(id));

        var row = Row(id);
        row.ActiveDayMask.ShouldBe(1L << 2);
        row.LastLaunchAt.ShouldBeNull();
        row.ActiveDayBase.ShouldNotBeNull();

        var fresh = NewId();
        await Service(on: false).ReportAsync(Report(fresh));
        var created = Row(fresh);
        created.ActiveDayBase.ShouldBeNull();
        created.ActiveDayMask.ShouldBeNull();
        created.LastLaunchAt.ShouldBeNull();
    }

    [Fact]
    public async Task With_tracking_off_nothing_is_stored()
    {
        var id = NewId();

        await Service(configure: o => o.TrackInstalls = false).ReportAsync(Report(id));

        using var scope = _site.Resolve<IScopeProvider>().CreateScope(autoComplete: true);
        scope.Database.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM {PwaInstallDto.TableName} WHERE deviceId = @0", id).ShouldBe(0);
    }

    [Fact]
    public async Task The_service_reports_off_when_the_switch_or_tracking_is_off()
    {
        (await Service(on: false).GetRetentionAsync()).Enabled.ShouldBeFalse();
        (await Service(configure: o => o.TrackInstalls = false).GetRetentionAsync()).Enabled.ShouldBeFalse();
        (await Service().GetRetentionAsync()).Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task The_default_body_reports_the_feature_as_off()
    {
        IPwaInstallService legacy = new LegacyService();

        var retention = await legacy.GetRetentionAsync();

        retention.Enabled.ShouldBeFalse();
        retention.Cohort.ShouldBe(0);
        retention.MedianActiveDaysFirst30.ShouldBeNull();
    }

    [Fact]
    public async Task The_enabled_path_counts_seeded_cohort_rows_and_skips_devices_outside_it()
    {
        var service = Service();
        var before = await service.GetRetentionAsync();

        await InstalledDevice(40, mask: 1L << 8);
        var outside = NewId();
        await Service(on: false).ReportAsync(Report(outside));

        var after = await service.GetRetentionAsync();

        after.Cohort.ShouldBe(before.Cohort + 1);
        after.Day7.Eligible.ShouldBe(before.Day7.Eligible + 1);
        after.Day7.Retained.ShouldBe(before.Day7.Retained + 1);
        after.Day30.Eligible.ShouldBe(before.Day30.Eligible + 1);
        after.Day30.Retained.ShouldBe(before.Day30.Retained);
    }

    [Fact]
    public void The_option_is_off_by_default()
    {
        new PwaOptions().TrackActiveDays.ShouldBeFalse();
    }

    private static DateTime Days(int ago) => Today.AddDays(-ago);

    [Fact]
    public void Retention_counts_eligible_and_retained_for_day_7_and_30()
    {
        var now = DateTime.UtcNow;
        var result = PwaActiveDays.Compute(
        [
            (Days(40), 1L << 35, null),     // eligible for both, retained for both
            (Days(40), 1L << 10, null),     // eligible for both, retained for day 7 only
            (Days(40), 1L << 3, null),      // eligible for both, retained for neither
            (Days(10), 1L << 8, null),      // eligible for day 7 only, retained
            (Days(3), 1L << 2, null),       // not eligible
            (Days(7), 0L, null),            // exactly 7 days: eligible, not retained
        ], now);

        result.Enabled.ShouldBeTrue();
        result.Cohort.ShouldBe(6);
        result.Day7.Day.ShouldBe(7);
        result.Day7.Eligible.ShouldBe(5);
        result.Day7.Retained.ShouldBe(3);
        result.Day30.Day.ShouldBe(30);
        result.Day30.Eligible.ShouldBe(3);
        result.Day30.Retained.ShouldBe(1);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(30)]
    public void Day_N_is_retained_by_the_mask_alone_or_by_the_last_launch_alone_and_not_one_day_short(int n)
    {
        var now = DateTime.UtcNow;
        var baseDay = Days(n + 10);

        PwaRetentionDay Of(long mask, DateTime? last) =>
            (n == 7
                ? PwaActiveDays.Compute([(baseDay, mask, last)], now).Day7
                : PwaActiveDays.Compute([(baseDay, mask, last)], now).Day30);

        Of(1L << n, null).Retained.ShouldBe(1);
        Of(1L << (n - 1), null).Retained.ShouldBe(0);
        Of(0L, baseDay.AddDays(n)).Retained.ShouldBe(1);
        Of(0L, baseDay.AddDays(n - 1)).Retained.ShouldBe(0);
        Of(0L, baseDay.AddDays(n - 1)).Eligible.ShouldBe(1);
    }

    [Fact]
    public void Retention_falls_back_to_the_last_launch_beyond_the_mask()
    {
        var now = DateTime.UtcNow;
        var result = PwaActiveDays.Compute(
        [
            (Days(100), 0L, now),                 // launched on day 100
            (Days(100), 0L, Days(100).AddDays(6)), // last launch before day 7
            (Days(100), 0L, null),
        ], now);

        result.Day7.Eligible.ShouldBe(3);
        result.Day7.Retained.ShouldBe(1);
        result.Day30.Retained.ShouldBe(1);
    }

    [Fact]
    public void Retention_reads_unspecified_values_as_utc()
    {
        var now = DateTime.UtcNow;
        var result = PwaActiveDays.Compute(
            [(DateTime.SpecifyKind(Days(8), DateTimeKind.Unspecified), 1L << 7, DateTime.SpecifyKind(Days(1), DateTimeKind.Unspecified))],
            now);

        result.Day7.Eligible.ShouldBe(1);
        result.Day7.Retained.ShouldBe(1);
    }

    [Fact]
    public void The_median_counts_distinct_days_one_to_twenty_nine_over_day_30_eligible_devices()
    {
        var now = DateTime.UtcNow;
        long Bits(params int[] days) => days.Aggregate(0L, (m, d) => m | (1L << d));

        // Counts 3, 1, 5 and 0 (bits past day 29 do not count); the fifth device is not eligible.
        var four = PwaActiveDays.Compute(
        [
            (Days(31), Bits(1, 2, 3), null),
            (Days(31), Bits(1), null),
            (Days(31), Bits(1, 2, 3, 4, 5), null),
            (Days(31), Bits(30, 40), null),
            (Days(5), Bits(1, 2, 3, 4), null),
        ], now);
        four.MedianActiveDaysFirst30.ShouldBe(2.0);

        var odd = PwaActiveDays.Compute(
        [
            (Days(31), Bits(1, 2, 3), null),
            (Days(31), Bits(1), null),
            (Days(31), Bits(1, 2, 3, 4, 5), null),
        ], now);
        odd.MedianActiveDaysFirst30.ShouldBe(3.0);

        // A device exactly 30 days old is eligible: 0, 1, 3, 5 and 8 give a median of 3.
        var boundary = PwaActiveDays.Compute(
        [
            (Days(31), Bits(1, 2, 3), null),
            (Days(31), Bits(1), null),
            (Days(31), Bits(1, 2, 3, 4, 5), null),
            (Days(31), Bits(30, 40), null),
            (Days(30), Bits(1, 2, 3, 4, 5, 6, 7, 8), null),
        ], now);
        boundary.MedianActiveDaysFirst30.ShouldBe(3.0);

        var single = PwaActiveDays.Compute([(Days(31), Bits(29, 1), null)], now);
        single.MedianActiveDaysFirst30.ShouldBe(2.0);
    }

    [Fact]
    public void An_empty_cohort_gives_zeros_and_no_median()
    {
        var result = PwaActiveDays.Compute([], DateTime.UtcNow);

        result.Cohort.ShouldBe(0);
        (result.Day7.Eligible + result.Day7.Retained + result.Day30.Eligible + result.Day30.Retained).ShouldBe(0);
        result.MedianActiveDaysFirst30.ShouldBeNull();
    }

    [Fact]
    public void Devices_with_no_base_are_not_in_the_cohort()
    {
        var result = PwaActiveDays.Compute([(null, null, null), (Days(10), 0L, null)], DateTime.UtcNow);

        result.Cohort.ShouldBe(1);
    }

    private sealed class LegacyService : IPwaInstallService
    {
        public Task ReportAsync(PwaReportRequest report, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<PwaInstallModel>> GetAllAsync(bool installedOnly, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PwaInstallModel>>([]);

        public Task<PwaInstallSummary> GetSummaryAsync(CancellationToken ct = default) =>
            Task.FromResult(new PwaInstallSummary());
    }

    private sealed class StaticOptionsMonitor(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;

        public PwaOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }
}
