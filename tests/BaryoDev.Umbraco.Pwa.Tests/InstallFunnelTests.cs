using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>The install funnel: what is stored, what is ignored with the switch off, and the maths.</summary>
[Collection(UmbracoCollection.Name)]
public class InstallFunnelTests
{
    private readonly UmbracoSiteFixture _site;

    public InstallFunnelTests(UmbracoSiteFixture site) => _site = site;

    private PwaInstallService Service(bool funnel = true, Action<PwaOptions>? configure = null)
    {
        var options = new PwaOptions { TrackInstallFunnel = funnel };
        configure?.Invoke(options);
        return new(_site.Resolve<IScopeProvider>(), new StaticOptionsMonitor(options));
    }

    private async Task<PwaInstallModel?> Find(string id) =>
        (await _site.Resolve<IPwaInstallService>().GetAllAsync(false)).FirstOrDefault(x => x.DeviceId == id);

    private static PwaReportRequest Report(
        string id,
        string platform = "android",
        DateTime? eligible = null,
        DateTime? shown = null,
        string? outcome = null,
        int? dismissCount = null) => new()
    {
        DeviceId = id,
        DisplayMode = "browser",
        Platform = platform,
        PromptEligibleAt = eligible,
        PromptShownAt = shown,
        PromptOutcome = outcome,
        DismissCount = dismissCount,
    };

    [Fact]
    public async Task A_dismissal_is_stored_as_a_dismissal()
    {
        var id = $"funnel-dismiss-{Guid.NewGuid():N}";
        var at = DateTime.UtcNow.AddMinutes(-5);

        await Service().ReportAsync(Report(id, eligible: at, shown: at, outcome: "dismissed", dismissCount: 1));

        var row = await Find(id);
        row!.PromptOutcome.ShouldBe("dismissed");
        row.DismissCount.ShouldBe(1);
        row.PromptEligibleAt.ShouldNotBeNull();
        row.PromptShownAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_dismiss_count_increments_and_never_decreases()
    {
        var id = $"funnel-count-{Guid.NewGuid():N}";
        var service = Service();

        await service.ReportAsync(Report(id, outcome: "dismissed", dismissCount: 1));
        await service.ReportAsync(Report(id, outcome: "dismissed", dismissCount: 2));
        (await Find(id))!.DismissCount.ShouldBe(2);

        await service.ReportAsync(Report(id, outcome: "dismissed", dismissCount: 1));
        (await Find(id))!.DismissCount.ShouldBe(2);

        await service.ReportAsync(Report(id));
        (await Find(id))!.DismissCount.ShouldBe(2);

        await service.ReportAsync(Report(id, dismissCount: -4));
        (await Find(id))!.DismissCount.ShouldBe(2);
    }

    [Fact]
    public async Task The_earliest_eligible_time_is_kept_and_the_latest_shown_time_wins()
    {
        var id = $"funnel-times-{Guid.NewGuid():N}";
        var first = DateTime.UtcNow.AddDays(-3);
        var later = DateTime.UtcNow.AddDays(-1);
        var service = Service();

        await service.ReportAsync(Report(id, eligible: later, shown: first));
        await service.ReportAsync(Report(id, eligible: first, shown: later));
        await service.ReportAsync(Report(id, eligible: later, shown: first.AddHours(1)));

        var row = (await Find(id))!;
        Math.Abs((row.PromptEligibleAt!.Value.ToUniversalTime() - first).TotalSeconds).ShouldBeLessThan(2);
        Math.Abs((row.PromptShownAt!.Value.ToUniversalTime() - first.AddHours(1)).TotalSeconds).ShouldBeLessThan(2);
    }

    [Theory]
    [InlineData("maybe")]
    [InlineData("<script>")]
    [InlineData("")]
    public async Task An_unknown_outcome_is_dropped_but_the_report_is_kept(string outcome)
    {
        var id = $"funnel-bad-{Guid.NewGuid():N}";

        await Service().ReportAsync(Report(id, outcome: outcome, eligible: DateTime.UtcNow.AddYears(-20), dismissCount: 5000));

        var row = (await Find(id))!;
        row.PromptOutcome.ShouldBeNull();
        row.PromptEligibleAt.ShouldBeNull();
        row.DismissCount.ShouldBeNull();
    }

    [Fact]
    public async Task Nothing_is_stored_when_the_funnel_is_off_even_if_a_client_sends_it()
    {
        var id = $"funnel-off-{Guid.NewGuid():N}";
        var at = DateTime.UtcNow.AddMinutes(-5);

        await Service(funnel: false).ReportAsync(Report(id, eligible: at, shown: at, outcome: "dismissed", dismissCount: 3));

        var row = (await Find(id))!;
        row.PromptEligibleAt.ShouldBeNull();
        row.PromptShownAt.ShouldBeNull();
        row.PromptOutcome.ShouldBeNull();
        row.DismissCount.ShouldBeNull();
    }

    [Fact]
    public async Task Turning_the_funnel_off_later_leaves_stored_values_untouched()
    {
        var id = $"funnel-later-{Guid.NewGuid():N}";
        await Service().ReportAsync(Report(id, eligible: DateTime.UtcNow.AddHours(-1), outcome: "dismissed", dismissCount: 2));

        await Service(funnel: false).ReportAsync(Report(id, outcome: "accepted", dismissCount: 9));

        var row = (await Find(id))!;
        row.PromptOutcome.ShouldBe("dismissed");
        row.DismissCount.ShouldBe(2);
    }

    [Fact]
    public async Task Nothing_is_stored_when_tracking_is_off_whatever_the_funnel_says()
    {
        var id = $"funnel-notrack-{Guid.NewGuid():N}";

        await Service(configure: o => o.TrackInstalls = false).ReportAsync(Report(id, eligible: DateTime.UtcNow, outcome: "dismissed"));

        (await Find(id)).ShouldBeNull();
    }

    [Fact]
    public async Task The_service_funnel_is_empty_and_disabled_when_the_switch_is_off()
    {
        var funnel = await Service(funnel: false).GetInstallFunnelAsync();

        funnel.Enabled.ShouldBeFalse();
        (funnel.Eligible + funnel.Prompted + funnel.Dismissed + funnel.Accepted + funnel.PlatformsWithoutPromptApi).ShouldBe(0);
    }

    [Fact]
    public async Task The_service_funnel_counts_stored_rows_when_the_switch_is_on()
    {
        var unique = Guid.NewGuid().ToString("N");
        var service = Service();
        var before = await service.GetInstallFunnelAsync();
        var now = DateTime.UtcNow.AddMinutes(-1);

        await service.ReportAsync(Report($"f-a-{unique}", eligible: now, shown: now, outcome: "dismissed", dismissCount: 1));
        await service.ReportAsync(Report($"f-b-{unique}", eligible: now, shown: now, outcome: "accepted"));
        await service.ReportAsync(Report($"f-c-{unique}", platform: "ios"));

        var after = await service.GetInstallFunnelAsync();

        after.Enabled.ShouldBeTrue();
        (after.Eligible - before.Eligible).ShouldBe(2);
        (after.Prompted - before.Prompted).ShouldBe(2);
        (after.Dismissed - before.Dismissed).ShouldBe(1);
        (after.Accepted - before.Accepted).ShouldBe(1);
        (after.PlatformsWithoutPromptApi - before.PlatformsWithoutPromptApi).ShouldBe(1);
    }

    [Fact]
    public void A_device_with_no_prompt_event_is_left_out_of_the_denominator_not_counted_as_ineligible()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var funnel = PwaFunnel.Count(
        [
            ("android", at, at, "dismissed", 1),
            ("android", at, at, "accepted", null),
            ("android", at, null, null, null),
            ("ios", null, null, null, null),
            ("ios", null, null, null, null),
            ("other", null, null, null, null),
            ("windows", null, null, null, null),
        ]);

        funnel.Eligible.ShouldBe(3);
        funnel.Prompted.ShouldBe(2);
        funnel.Dismissed.ShouldBe(1);
        funnel.Accepted.ShouldBe(1);
        funnel.PlatformsWithoutPromptApi.ShouldBe(3);
    }

    [Fact]
    public void A_device_that_dismissed_then_accepted_counts_in_both_steps()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var funnel = PwaFunnel.Count([("android", at, at, "accepted", 2)]);

        funnel.Dismissed.ShouldBe(1);
        funnel.Accepted.ShouldBe(1);
    }

    [Fact]
    public void An_empty_funnel_is_all_zero()
    {
        var funnel = PwaFunnel.Count([]);

        (funnel.Eligible + funnel.Prompted + funnel.Dismissed + funnel.Accepted + funnel.PlatformsWithoutPromptApi).ShouldBe(0);
    }

    [Fact]
    public async Task The_default_funnel_counts_from_the_rows()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        IPwaInstallService legacy = new LegacyService(
        [
            new PwaInstallModel { DeviceId = "a", Platform = "android", PromptEligibleAt = at, PromptShownAt = at, PromptOutcome = "dismissed", DismissCount = 1 },
            new PwaInstallModel { DeviceId = "b", Platform = "ios" },
        ]);

        var funnel = await legacy.GetInstallFunnelAsync();

        funnel.Eligible.ShouldBe(1);
        funnel.Dismissed.ShouldBe(1);
        funnel.PlatformsWithoutPromptApi.ShouldBe(1);
    }

    [Fact]
    public void The_client_script_only_carries_the_funnel_when_the_switch_is_on()
    {
        static string Client(PwaOptions o) => new PwaAssetGenerator(new StaticOptionsMonitor(o)).Client();

        Client(new PwaOptions()).ShouldContain("var FUNNEL = false;");
        Client(new PwaOptions { TrackInstallFunnel = true }).ShouldContain("var FUNNEL = true;");
        Client(new PwaOptions { TrackInstallFunnel = true, TrackInstalls = false }).ShouldContain("var FUNNEL = false;");
    }

    private sealed class LegacyService(IReadOnlyList<PwaInstallModel> rows) : IPwaInstallService
    {
        public Task ReportAsync(PwaReportRequest report, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<PwaInstallModel>> GetAllAsync(bool installedOnly, CancellationToken ct = default) =>
            Task.FromResult(rows);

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
