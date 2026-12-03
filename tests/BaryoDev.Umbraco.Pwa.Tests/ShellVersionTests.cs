using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>The generated shell version, how it is reported and stored, and the spread built from it.</summary>
[Collection(UmbracoCollection.Name)]
public class ShellVersionTests
{
    private static readonly Regex VersionLine = new("const SHELL_VERSION = \"([0-9a-f]*)\";");

    private readonly UmbracoSiteFixture _site;

    public ShellVersionTests(UmbracoSiteFixture site) => _site = site;

    private static string Worker(Action<PwaOptions>? configure = null, string pathBase = "")
    {
        var options = new PwaOptions();
        configure?.Invoke(options);
        return new PwaAssetGenerator(new StaticOptionsMonitor(options)).ServiceWorker(pathBase);
    }

    private static string VersionOf(string worker)
    {
        var m = VersionLine.Match(worker);
        m.Success.ShouldBeTrue();
        return m.Groups[1].Value;
    }

    [Fact]
    public void The_version_is_a_short_hex_hash()
    {
        VersionOf(Worker()).ShouldMatch("^[0-9a-f]{7,12}$");
    }

    [Fact]
    public void Two_generations_of_the_same_options_give_the_same_version()
    {
        Worker().ShouldBe(Worker());
        VersionOf(Worker(o => o.ServiceWorker.CachePrefix = "x"))
            .ShouldBe(VersionOf(Worker(o => o.ServiceWorker.CachePrefix = "x")));
    }

    [Fact]
    public void Changing_anything_in_the_generated_worker_changes_the_version()
    {
        var baseline = VersionOf(Worker());

        var variants = new[]
        {
            Worker(o => o.ServiceWorker.CachePrefix = "other"),
            Worker(o => o.ServiceWorker.Version = "9.9.9"),
            Worker(o => o.ServiceWorker.ApiPrefix = "/data/"),
            Worker(o => o.ServiceWorker.NavigationFallback = "/offline"),
            Worker(o => o.ServiceWorker.SkipPaths = new() { "/umbraco/", "/members/" }),
            Worker(o => o.ServiceWorker.ImportScripts = new() { "/extra.js" }),
            Worker(pathBase: "/app"),
        };

        foreach (var variant in variants)
        {
            VersionOf(variant).ShouldNotBe(baseline);
        }

        variants.Select(VersionOf).Distinct().Count().ShouldBe(variants.Length);
    }

    [Fact]
    public void The_version_is_the_hash_of_the_worker_text_without_the_constant_itself()
    {
        var worker = Worker();
        var blanked = VersionLine.Replace(worker, "const SHELL_VERSION = \"\";");
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blanked))).ToLowerInvariant();

        expected.ShouldStartWith(VersionOf(worker));
    }

    [Fact]
    public void The_cleanup_keeps_the_meta_cache_and_the_worker_answers_the_page()
    {
        var worker = Worker();

        worker.ShouldContain("k !== META");
        worker.ShouldContain("event.data.type === \"shell-version\"");
    }

    [Fact]
    public void The_client_only_asks_for_the_shell_when_tracking_is_on()
    {
        var on = new PwaAssetGenerator(new StaticOptionsMonitor(new PwaOptions())).Client();
        var off = new PwaAssetGenerator(new StaticOptionsMonitor(new PwaOptions { TrackInstalls = false })).Client();

        on.ShouldContain("var TRACK = true;");
        off.ShouldContain("var TRACK = false;");
        // The ask sits behind the same early return as the report itself.
        off.IndexOf("if (!TRACK) return;", StringComparison.Ordinal)
            .ShouldBeLessThan(off.IndexOf("shellInfo(function", StringComparison.Ordinal));
    }

    private PwaInstallService Service(PwaOptions? options = null) =>
        new(_site.Resolve<IScopeProvider>(), new StaticOptionsMonitor(options ?? new PwaOptions()));

    private async Task<PwaInstallModel?> Find(string id) =>
        (await _site.Resolve<IPwaInstallService>().GetAllAsync(false)).FirstOrDefault(x => x.DeviceId == id);

    private static PwaReportRequest Report(string id, string? version, DateTime? at = null) => new()
    {
        DeviceId = id,
        DisplayMode = "standalone",
        Platform = "android",
        Installed = true,
        ShellVersion = version,
        ShellUpdatedAt = at,
    };

    [Fact]
    public async Task A_reported_shell_version_and_time_are_stored()
    {
        var id = $"shell-{Guid.NewGuid():N}";
        var at = DateTime.UtcNow.AddDays(-3);

        await Service().ReportAsync(Report(id, "ABC1234", at));

        var row = await Find(id);
        row.ShouldNotBeNull();
        row!.ShellVersion.ShouldBe("abc1234");
        row.ShellUpdatedAt.ShouldNotBeNull();
        Math.Abs((row.ShellUpdatedAt!.Value.ToUniversalTime() - at).TotalSeconds).ShouldBeLessThan(2);
    }

    [Fact]
    public async Task A_later_report_without_shell_fields_keeps_what_was_stored()
    {
        var id = $"shell-keep-{Guid.NewGuid():N}";
        await Service().ReportAsync(Report(id, "abc1234", DateTime.UtcNow.AddDays(-1)));

        await Service().ReportAsync(Report(id, null));

        (await Find(id))!.ShellVersion.ShouldBe("abc1234");
    }

    [Fact]
    public async Task The_same_version_without_a_time_keeps_the_time_and_a_new_version_clears_it()
    {
        var id = $"shell-time-{Guid.NewGuid():N}";
        await Service().ReportAsync(Report(id, "abc1234", DateTime.UtcNow.AddDays(-1)));

        await Service().ReportAsync(Report(id, "abc1234"));
        var kept = await Find(id);
        kept!.ShellUpdatedAt.ShouldNotBeNull();

        await Service().ReportAsync(Report(id, "def5678"));
        var cleared = await Find(id);
        cleared!.ShellVersion.ShouldBe("def5678");
        cleared.ShellUpdatedAt.ShouldBeNull();
    }

    [Theory]
    [InlineData("not-hex")]
    [InlineData("<script>")]
    [InlineData("abc123abc123abc123")]
    [InlineData("abc 123")]
    [InlineData("")]
    public async Task An_invalid_shell_version_is_dropped_but_the_report_is_kept(string version)
    {
        var id = $"shell-bad-{Guid.NewGuid():N}";

        await Service().ReportAsync(Report(id, version, DateTime.UtcNow));

        var row = await Find(id);
        row.ShouldNotBeNull();
        row!.ShellVersion.ShouldBeNull();
        row.ShellUpdatedAt.ShouldBeNull();
    }

    [Fact]
    public async Task Nothing_is_stored_when_tracking_is_off()
    {
        var id = $"shell-off-{Guid.NewGuid():N}";

        await Service(new PwaOptions { TrackInstalls = false }).ReportAsync(Report(id, "abc1234", DateTime.UtcNow));

        (await Find(id)).ShouldBeNull();
    }

    [Fact]
    public void The_spread_groups_by_version_with_percentages_earliest_activation_and_unknown_last()
    {
        var early = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var late = early.AddDays(10);

        var spread = PwaShellSpread.Group(
        [
            ("bbb2222", late),
            ("aaa1111", late),
            ("aaa1111", early),
            ("aaa1111", (DateTime?)null),
            (null, null),
            (null, null),
            ("bbb2222", null),
            ("ccc3333", null),
        ]);

        spread.Select(s => s.ShellVersion).ToArray().ShouldBe(new string?[] { "aaa1111", "bbb2222", null, "ccc3333" });
        spread.Select(s => s.Devices).ToArray().ShouldBe(new[] { 3, 2, 2, 1 });
        spread.Select(s => s.Percent).ToArray().ShouldBe(new[] { 37.5, 25.0, 25.0, 12.5 });
        spread[0].ActivatedAt.ShouldBe(early);
        spread[1].ActivatedAt.ShouldBe(late);
        spread[2].ActivatedAt.ShouldBeNull();
    }

    [Fact]
    public void An_empty_spread_is_empty()
    {
        PwaShellSpread.Group([]).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_service_spread_counts_installed_devices_only()
    {
        var unique = Guid.NewGuid().ToString("N")[..8];
        var version = unique;
        var service = Service();
        await service.ReportAsync(Report($"spread-a-{unique}", version, DateTime.UtcNow.AddDays(-2)));
        await service.ReportAsync(Report($"spread-b-{unique}", version, DateTime.UtcNow.AddDays(-5)));
        await service.ReportAsync(new PwaReportRequest
        {
            DeviceId = $"spread-tab-{unique}",
            DisplayMode = "browser",
            Platform = "android",
            Installed = false,
            ShellVersion = version,
            ShellUpdatedAt = DateTime.UtcNow,
        });

        var share = (await service.GetShellSpreadAsync()).Single(s => s.ShellVersion == version);

        share.Devices.ShouldBe(2);
        share.ActivatedAt.ShouldNotBeNull();
        share.ActivatedAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        (await service.GetShellSpreadAsync()).Sum(s => s.Percent).ShouldBeInRange(99.0, 101.0);
    }

    [Fact]
    public async Task The_default_spread_uses_the_shell_fields_of_the_installed_rows()
    {
        var at = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Unspecified);
        IPwaInstallService legacy = new LegacyService(
        [
            new PwaInstallModel { DeviceId = "a", ShellVersion = "aaa1111", ShellUpdatedAt = at },
            new PwaInstallModel { DeviceId = "b", ShellVersion = "aaa1111" },
            new PwaInstallModel { DeviceId = "c" },
        ]);

        var spread = await legacy.GetShellSpreadAsync();

        spread.Select(s => s.ShellVersion).ToArray().ShouldBe(new string?[] { "aaa1111", null });
        spread[0].Devices.ShouldBe(2);
        spread[0].ActivatedAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);
    }

    [Fact]
    public void The_worker_records_activation_only_when_tracking_is_on()
    {
        var on = Worker();
        var off = Worker(o => o.TrackInstalls = false);

        on.ShouldContain("const TRACK = true;");
        on.ShouldContain("TRACK ? recordActivation()");
        off.ShouldContain("const TRACK = false;");
        off.ShouldContain("TRACK ? recordActivation()");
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
