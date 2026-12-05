using System.Globalization;
using System.Text.RegularExpressions;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>Offline use: the month rules, the switch, the totals and what the generated scripts carry.</summary>
[Collection(UmbracoCollection.Name)]
public class OfflineUseTests
{
    private static readonly string ThisMonth = DateTime.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    private static readonly string LastMonth = DateTime.UtcNow.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private readonly UmbracoSiteFixture _site;

    public OfflineUseTests(UmbracoSiteFixture site) => _site = site;

    private PwaInstallService Service(bool offline = true, Action<PwaOptions>? configure = null)
    {
        var options = new PwaOptions { TrackOfflineUse = offline };
        configure?.Invoke(options);
        return new(_site.Resolve<IScopeProvider>(), new StaticOptionsMonitor(options));
    }

    private async Task<PwaInstallModel?> Find(string id) =>
        (await _site.Resolve<IPwaInstallService>().GetAllAsync(false)).FirstOrDefault(x => x.DeviceId == id);

    private static PwaReportRequest Report(string id, string? month, int? launches, int? served, string platform = "android") => new()
    {
        DeviceId = id,
        DisplayMode = "browser",
        Platform = platform,
        OfflineMonth = month,
        OfflineLaunches = launches,
        CacheServedCount = served,
    };

    private static string Worker(Action<PwaOptions>? configure = null)
    {
        var options = new PwaOptions();
        configure?.Invoke(options);
        return new PwaAssetGenerator(new StaticOptionsMonitor(options)).ServiceWorker();
    }

    private static string Client(Action<PwaOptions>? configure = null)
    {
        var options = new PwaOptions();
        configure?.Invoke(options);
        return new PwaAssetGenerator(new StaticOptionsMonitor(options)).Client();
    }

    [Fact]
    public async Task A_reported_month_and_counters_are_stored()
    {
        var id = $"offline-store-{Guid.NewGuid():N}";

        await Service().ReportAsync(Report(id, ThisMonth, 3, 40));

        var row = (await Find(id))!;
        row.OfflineMonth.ShouldBe(ThisMonth);
        row.OfflineLaunches.ShouldBe(3);
        row.CacheServedCount.ShouldBe(40);
    }

    [Fact]
    public async Task The_same_month_keeps_the_larger_value_of_each_counter()
    {
        var id = $"offline-same-{Guid.NewGuid():N}";
        var service = Service();

        await service.ReportAsync(Report(id, ThisMonth, 5, 10));
        await service.ReportAsync(Report(id, ThisMonth, 3, 20));

        var row = (await Find(id))!;
        row.OfflineLaunches.ShouldBe(5);
        row.CacheServedCount.ShouldBe(20);
    }

    [Fact]
    public async Task A_newer_month_replaces_even_with_smaller_values()
    {
        var id = $"offline-newer-{Guid.NewGuid():N}";
        var service = Service();

        await service.ReportAsync(Report(id, LastMonth, 9, 90));
        await service.ReportAsync(Report(id, ThisMonth, 1, 2));

        var row = (await Find(id))!;
        row.OfflineMonth.ShouldBe(ThisMonth);
        row.OfflineLaunches.ShouldBe(1);
        row.CacheServedCount.ShouldBe(2);
    }

    [Fact]
    public async Task An_older_month_is_ignored()
    {
        var id = $"offline-older-{Guid.NewGuid():N}";
        var service = Service();

        await service.ReportAsync(Report(id, ThisMonth, 4, 4));
        await service.ReportAsync(Report(id, LastMonth, 99, 99));

        var row = (await Find(id))!;
        row.OfflineMonth.ShouldBe(ThisMonth);
        row.OfflineLaunches.ShouldBe(4);
        row.CacheServedCount.ShouldBe(4);
    }

    [Fact]
    public async Task A_report_without_counters_keeps_what_was_stored()
    {
        var id = $"offline-keep-{Guid.NewGuid():N}";
        var service = Service();

        await service.ReportAsync(Report(id, ThisMonth, 4, 8));
        await service.ReportAsync(Report(id, null, null, null));

        var row = (await Find(id))!;
        row.OfflineMonth.ShouldBe(ThisMonth);
        row.OfflineLaunches.ShouldBe(4);
        row.CacheServedCount.ShouldBe(8);
    }

    [Theory]
    [InlineData("2026-13")]
    [InlineData("2026-1")]
    [InlineData("2026-12-01")]
    [InlineData("<script>")]
    [InlineData("abcd-ef")]
    [InlineData("1999-01")]
    [InlineData("2999-01")]
    [InlineData("")]
    public async Task An_invalid_month_is_dropped_but_the_report_is_kept(string month)
    {
        var id = $"offline-badmonth-{Guid.NewGuid():N}";

        await Service().ReportAsync(Report(id, month, 5, 5));

        var row = (await Find(id))!;
        row.OfflineMonth.ShouldBeNull();
        row.OfflineLaunches.ShouldBeNull();
        row.CacheServedCount.ShouldBeNull();
    }

    [Fact]
    public async Task A_negative_or_missing_counter_drops_the_whole_set()
    {
        var negative = $"offline-neg-{Guid.NewGuid():N}";
        var missing = $"offline-missing-{Guid.NewGuid():N}";

        await Service().ReportAsync(Report(negative, ThisMonth, -1, 5));
        await Service().ReportAsync(Report(missing, ThisMonth, 5, null));

        (await Find(negative))!.OfflineMonth.ShouldBeNull();
        (await Find(missing))!.OfflineMonth.ShouldBeNull();
    }

    [Fact]
    public async Task A_huge_counter_is_clamped()
    {
        var id = $"offline-huge-{Guid.NewGuid():N}";

        await Service().ReportAsync(Report(id, ThisMonth, int.MaxValue, int.MaxValue));

        var row = (await Find(id))!;
        row.OfflineLaunches.ShouldBe(PwaOfflineMonth.MaxCount);
        row.CacheServedCount.ShouldBe(PwaOfflineMonth.MaxCount);
    }

    [Fact]
    public async Task Nothing_is_stored_when_the_switch_is_off_even_if_a_client_sends_it()
    {
        var id = $"offline-off-{Guid.NewGuid():N}";

        await Service(offline: false).ReportAsync(Report(id, ThisMonth, 5, 50));

        var row = (await Find(id))!;
        row.OfflineMonth.ShouldBeNull();
        row.OfflineLaunches.ShouldBeNull();
        row.CacheServedCount.ShouldBeNull();
    }

    [Fact]
    public async Task Turning_the_switch_off_later_leaves_stored_values_untouched()
    {
        var id = $"offline-later-{Guid.NewGuid():N}";
        await Service().ReportAsync(Report(id, ThisMonth, 2, 20));

        await Service(offline: false).ReportAsync(Report(id, ThisMonth, 9, 90));

        var row = (await Find(id))!;
        row.OfflineLaunches.ShouldBe(2);
        row.CacheServedCount.ShouldBe(20);
    }

    [Fact]
    public async Task Nothing_is_stored_when_tracking_is_off_whatever_the_switch_says()
    {
        var id = $"offline-notrack-{Guid.NewGuid():N}";
        await Service().ReportAsync(Report(id, ThisMonth, 2, 20));

        await Service(configure: o => o.TrackInstalls = false).ReportAsync(Report(id, ThisMonth, 9, 90));

        var row = (await Find(id))!;
        row.OfflineMonth.ShouldBe(ThisMonth);
        row.OfflineLaunches.ShouldBe(2);
        row.CacheServedCount.ShouldBe(20);
    }

    [Fact]
    public void Month_validation_pins_its_edges()
    {
        static DateTime At(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);
        var midMonth = At(2026, 6, 15);

        PwaOfflineMonth.Valid("2014-12", midMonth).ShouldBeNull();
        PwaOfflineMonth.Valid("2015-01", midMonth).ShouldBe("2015-01");
        PwaOfflineMonth.Valid("2026-06", midMonth).ShouldBe("2026-06");
        PwaOfflineMonth.Valid("2026-07", midMonth).ShouldBeNull();
        PwaOfflineMonth.Valid("2026-07", At(2026, 6, 29, 23, 59)).ShouldBeNull();
        PwaOfflineMonth.Valid("2026-07", At(2026, 6, 30)).ShouldBe("2026-07");
        PwaOfflineMonth.Valid("2026-08", At(2026, 6, 30, 23)).ShouldBeNull();
        PwaOfflineMonth.Valid("2026-12", At(2026, 12, 31, 12)).ShouldBe("2026-12");
        PwaOfflineMonth.Valid("2027-01", At(2026, 12, 31, 12)).ShouldBe("2027-01");
        PwaOfflineMonth.Valid("2027-02", At(2026, 12, 31, 12)).ShouldBeNull();
    }

    [Fact]
    public async Task The_service_totals_one_month_and_splits_by_platform()
    {
        var unique = Guid.NewGuid().ToString("N");
        var service = Service();
        var before = await service.GetOfflineUseAsync(ThisMonth);

        await service.ReportAsync(Report($"o-a-{unique}", ThisMonth, 2, 20, "android"));
        await service.ReportAsync(Report($"o-b-{unique}", ThisMonth, 3, 30, "android"));
        await service.ReportAsync(Report($"o-c-{unique}", ThisMonth, 1, 5, "ios"));
        await service.ReportAsync(Report($"o-d-{unique}", LastMonth, 100, 1000, "ios"));

        var after = await service.GetOfflineUseAsync(ThisMonth);

        after.Enabled.ShouldBeTrue();
        after.Month.ShouldBe(ThisMonth);
        (after.OfflineLaunches - before.OfflineLaunches).ShouldBe(6);
        (after.CacheServed - before.CacheServed).ShouldBe(55);
        (after.Devices - before.Devices).ShouldBe(3);

        long Served(PwaOfflineUse u, string p) => u.ByPlatform.FirstOrDefault(x => x.Platform == p)?.CacheServed ?? 0;
        (Served(after, "android") - Served(before, "android")).ShouldBe(50);
        (Served(after, "ios") - Served(before, "ios")).ShouldBe(5);
    }

    [Fact]
    public async Task The_service_defaults_to_the_current_month_and_rejects_a_bad_one()
    {
        (await Service().GetOfflineUseAsync()).Month.ShouldBe(ThisMonth);

        await Should.ThrowAsync<ArgumentException>(async () => await Service().GetOfflineUseAsync("nope"));
    }

    [Fact]
    public async Task The_service_reports_off_and_empty_when_the_switch_is_off()
    {
        var use = await Service(offline: false).GetOfflineUseAsync(ThisMonth);

        use.Enabled.ShouldBeFalse();
        use.Month.ShouldBe(ThisMonth);
        (use.OfflineLaunches + use.CacheServed + use.Devices).ShouldBe(0);
        use.ByPlatform.ShouldBeEmpty();

        (await Service(configure: o => o.TrackInstalls = false).GetOfflineUseAsync()).Enabled.ShouldBeFalse();
    }

    [Fact]
    public async Task The_default_body_reports_the_feature_as_off()
    {
        IPwaInstallService legacy = new LegacyService();

        var use = await legacy.GetOfflineUseAsync("2026-03");

        use.Enabled.ShouldBeFalse();
        use.Month.ShouldBe("2026-03");
        use.ByPlatform.ShouldBeEmpty();
        (await legacy.GetOfflineUseAsync()).Month.ShouldBe(ThisMonth);
    }

    [Fact]
    public void The_by_platform_split_groups_blank_platforms_under_other_and_orders_by_served()
    {
        var split = PwaOfflineMonth.ByPlatform(
        [
            ("ios", 1, 5),
            (null, 2, 7),
            ("", 1, 1),
            ("android", null, 50),
        ]);

        split.Select(p => p.Platform).ToArray().ShouldBe(new[] { "android", "other", "ios" });
        split.Single(p => p.Platform == "other").CacheServed.ShouldBe(8);
        split.Single(p => p.Platform == "other").OfflineLaunches.ShouldBe(3);
    }

    [Fact]
    public void The_worker_counts_only_with_the_switch_on_and_tracking_on()
    {
        Worker().ShouldContain("const COUNT = false;");
        Worker(o => o.TrackOfflineUse = true).ShouldContain("const COUNT = true;");
        Worker(o => { o.TrackOfflineUse = true; o.TrackInstalls = false; }).ShouldContain("const COUNT = false;");
    }

    [Fact]
    public void The_worker_answers_with_counters_only_when_counting()
    {
        var worker = Worker(o => o.TrackOfflineUse = true);

        worker.ShouldContain("if (COUNT) {");
        worker.ShouldContain("answer.offlineMonth = u.month;");
        worker.ShouldContain("if (!COUNT) return;");
    }

    [Fact]
    public void The_counters_carry_no_request_data()
    {
        var worker = Worker(o => o.TrackOfflineUse = true);

        // The counting function takes one flag and nothing else, so no request, URL or path can reach it.
        worker.ShouldContain("function countUse(offlineNavigation) {");
        var countUse = worker[worker.IndexOf("function countUse(", StringComparison.Ordinal)..];
        countUse = countUse[..countUse.IndexOf("\n}\n", StringComparison.Ordinal)];
        countUse.ShouldNotContain("req");
        countUse.ShouldNotContain("url");
        countUse.ShouldNotContain("path");

        // The stored record has the month and the two numbers and nothing else.
        var record = Regex.Match(worker, @"JSON\.stringify\(\{ month: u\.month[^}]*\}\)");
        record.Success.ShouldBeTrue();
        Regex.Matches(record.Value, @"(\w+): ").Select(m => m.Groups[1].Value).ToArray()
            .ShouldBe(new[] { "month", "offlineLaunches", "cacheServed" });

        // The client forwards the same three values and nothing else.
        var client = Client(o => o.TrackOfflineUse = true);
        client.ShouldContain("body.offlineMonth = use.offlineMonth;");
        client.ShouldContain("body.offlineLaunches = use.offlineLaunches;");
        client.ShouldContain("body.cacheServedCount = use.cacheServed;");
    }

    [Fact]
    public void The_client_script_only_carries_offline_use_when_the_switch_is_on()
    {
        Client().ShouldContain("var USE = false;");
        Client(o => o.TrackOfflineUse = true).ShouldContain("var USE = true;");
        Client(o => { o.TrackOfflineUse = true; o.TrackInstalls = false; }).ShouldContain("var USE = false;");
    }

    [Fact]
    public void The_option_is_off_by_default()
    {
        new PwaOptions().TrackOfflineUse.ShouldBeFalse();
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
