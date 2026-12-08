using System.Globalization;
using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// Offline use as a browser sees it: the worker's counters, what it stores and answers, what the
/// page reports, and nothing at all with the switch off.
/// </summary>
/// <remarks>
/// The fixture site runs with TrackOfflineUse off, as the package does by default, so the plain
/// worker and client are the off case. The on case uses the test site's counting variants.
/// </remarks>
[Collection(LiveSiteCollection.Name)]
public class OfflineUseBehaviourTests
{
    private const string Report = "/umbraco/pwa/api/report";
    private const string MetaCache = "browsertest-meta";
    private const string UseKey = "/__baryodev-pwa-use";
    private const string CountingEntry = "/counting-entry";

    private static readonly string[] AllowedAnswerKeys =
        ["shellVersion", "shellUpdatedAt", "offlineMonth", "offlineLaunches", "cacheServed"];

    private static readonly string[] AllowedReportKeys =
    [
        "deviceId", "displayMode", "platform", "installed", "shellVersion", "shellUpdatedAt",
        "offlineMonth", "offlineLaunches", "cacheServedCount",
    ];

    private readonly LiveSiteFixture _site;

    public OfflineUseBehaviourTests(LiveSiteFixture site) => _site = site;

    private static string ThisMonth => DateTime.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Cache_served_requests_are_counted()
    {
        var page = await ControlledPage(CountingEntry);
        var start = await Ask(page);
        start.GetProperty("offlineMonth").GetString().ShouldBe(ThisMonth);
        start.GetProperty("offlineLaunches").GetInt32().ShouldBe(0);

        await page.EvaluateAsync(FetchIcon);
        await Settle(page);
        var before = (await Ask(page)).GetProperty("cacheServed").GetInt32();

        // Cached and online: the origin is still reached by the refresh, so nothing is counted.
        await page.EvaluateAsync(FetchIcon);
        await page.WaitForTimeoutAsync(500);
        (await Ask(page)).GetProperty("cacheServed").GetInt32().ShouldBe(before);

        // Cached and offline: answered without the origin.
        _site.DisableNetwork();
        try
        {
            await page.EvaluateAsync(FetchIcon);
            await page.WaitForTimeoutAsync(500);
            var after = await Ask(page);

            after.GetProperty("cacheServed").GetInt32().ShouldBe(before + 1);
            after.GetProperty("offlineLaunches").GetInt32().ShouldBe(0);
        }
        finally
        {
            // The proxy is shared by the whole collection, and not every class turns it back on.
            _site.EnableNetwork();
        }
    }

    private const string FetchIcon = "async () => { await fetch('/icon-192.png'); }";

    /// <summary>Fills the cache online, then makes <paramref name="times"/> cache-only requests offline.</summary>
    private async Task CountOffline(IPage page, int times)
    {
        await page.EvaluateAsync(FetchIcon);
        await Settle(page);
        _site.DisableNetwork();
        try
        {
            for (var i = 0; i < times; i++) await page.EvaluateAsync(FetchIcon);
            await page.WaitForTimeoutAsync(500);
        }
        finally
        {
            _site.EnableNetwork();
        }
    }

    [Fact]
    public async Task A_record_from_an_earlier_month_is_not_folded_into_this_month()
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        var last = DateTime.UtcNow.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
        await page.GotoAsync("/icon-192.png");
        await page.EvaluateAsync(
            $$"""
            async () => {
              const c = await caches.open('{{MetaCache}}');
              await c.put(new URL('{{UseKey}}', location.origin).href, new Response(
                JSON.stringify({ month: '{{last}}', offlineLaunches: 50, cacheServed: 50 }),
                { headers: { 'Content-Type': 'application/json' } }));
            }
            """);

        await page.GotoAsync(CountingEntry);
        await WaitForController(page);
        var answer = await Ask(page);

        answer.GetProperty("offlineMonth").GetString().ShouldBe(ThisMonth);
        answer.GetProperty("offlineLaunches").GetInt32().ShouldBe(0);
        answer.GetProperty("cacheServed").GetInt32().ShouldBeLessThan(50);
    }

    [Fact]
    public async Task A_worker_with_counting_off_removes_a_record_left_by_a_counting_build()
    {
        var page = await ControlledPage(CountingEntry);
        await CountOffline(page, 2);
        await page.WaitForTimeoutAsync(3000);
        (await StoredRecord(page)).GetProperty("cacheServed").GetInt32().ShouldBeGreaterThan(0);

        await page.EvaluateAsync(
            """
            async () => {
              for (const r of await navigator.serviceWorker.getRegistrations()) await r.unregister();
              const reg = await navigator.serviceWorker.register('/sw.js');
              const w = reg.installing || reg.waiting || reg.active;
              if (w.state !== 'activated') {
                await new Promise((resolve) => w.addEventListener('statechange', () => {
                  if (w.state === 'activated') resolve();
                }));
              }
            }
            """);
        await page.WaitForTimeoutAsync(500);

        var left = await page.EvaluateAsync<bool>(
            $"async () => !!(await (await caches.open('{MetaCache}')).match(new URL('{UseKey}', location.origin).href))");
        left.ShouldBeFalse();
    }

    [Fact]
    public async Task An_offline_navigation_counts_as_an_offline_launch_and_a_cache_served_request()
    {
        var page = await ControlledPage(CountingEntry);
        await page.EvaluateAsync("async () => { await fetch('/icon-192.png'); }");
        await Settle(page);
        var before = await Ask(page);

        _site.DisableNetwork();
        try
        {
            await page.GotoAsync($"/a-page-nobody-has-opened-{Guid.NewGuid():N}");
            await WaitForController(page);
            var after = await Ask(page);

            after.GetProperty("offlineLaunches").GetInt32().ShouldBe(1);
            after.GetProperty("cacheServed").GetInt32()
                .ShouldBeGreaterThan(before.GetProperty("cacheServed").GetInt32());
        }
        finally
        {
            _site.EnableNetwork();
        }
    }

    [Fact]
    public async Task The_counters_survive_a_worker_restart()
    {
        var page = await ControlledPage(CountingEntry);
        await CountOffline(page, 2);
        // The worker writes at most once every two seconds.
        await page.WaitForTimeoutAsync(3000);
        var stored = await StoredRecord(page);
        var served = stored.GetProperty("cacheServed").GetInt32();
        served.ShouldBeGreaterThan(0);

        // A new worker instance: the old one is unregistered, the caches are left alone.
        await page.EvaluateAsync(
            "async () => { for (const r of await navigator.serviceWorker.getRegistrations()) await r.unregister(); }");
        await page.ReloadAsync();
        await page.WaitForFunctionAsync(
            "async () => (await navigator.serviceWorker.getRegistrations()).length > 0", null, new() { Timeout = 20000 });
        await WaitForController(page);

        var restarted = await Ask(page);

        // Online, so nothing is counted after the restart and the answer is exactly what was stored.
        restarted.GetProperty("cacheServed").GetInt32().ShouldBe(served);
        restarted.GetProperty("offlineLaunches").GetInt32().ShouldBe(stored.GetProperty("offlineLaunches").GetInt32());
    }

    [Fact]
    public async Task The_stored_record_and_the_answer_carry_only_the_month_and_two_numbers()
    {
        var page = await ControlledPage(CountingEntry);
        await CountOffline(page, 2);
        await page.WaitForTimeoutAsync(3000);

        var record = await StoredRecord(page);

        record.EnumerateObject().Select(p => p.Name).Order().ToArray()
            .ShouldBe(new[] { "cacheServed", "month", "offlineLaunches" });
        record.GetProperty("month").GetString().ShouldBe(ThisMonth);
        record.GetProperty("cacheServed").ValueKind.ShouldBe(JsonValueKind.Number);
        record.GetProperty("offlineLaunches").ValueKind.ShouldBe(JsonValueKind.Number);
        var text = record.GetRawText();
        text.ShouldNotContain("icon");
        text.ShouldNotContain("http");
        text.ShouldNotContain("/");

        var answer = await Ask(page);
        answer.EnumerateObject().Select(p => p.Name).ShouldAllBe(n => AllowedAnswerKeys.Contains(n));
    }

    [Fact]
    public async Task The_next_report_carries_the_stored_counters_and_only_allowed_fields()
    {
        var page = await ControlledPage(CountingEntry);
        await CountOffline(page, 2);
        await page.WaitForTimeoutAsync(3000);

        // The first controlled load stores the worker's answer, the next one sends it.
        await page.ReloadAsync();
        await page.WaitForFunctionAsync(
            "() => localStorage.getItem('bd_pwa_use') !== null", null, new() { Timeout = 10000 });
        var (body, _) = await ReportFrom(page, () => page.ReloadAsync());

        body.EnumerateObject().Select(p => p.Name).ShouldAllBe(n => AllowedReportKeys.Contains(n));
        body.GetProperty("offlineMonth").GetString().ShouldBe(ThisMonth);
        body.GetProperty("offlineLaunches").GetInt32().ShouldBeGreaterThanOrEqualTo(0);
        body.GetProperty("cacheServedCount").GetInt32().ShouldBeGreaterThan(0);
        body.GetRawText().ShouldNotContain("icon");
    }

    [Fact]
    public async Task With_the_switch_off_nothing_is_counted_stored_answered_or_sent()
    {
        var page = await ControlledPage(LiveSiteFixture.EntryPage);
        await page.EvaluateAsync("async () => { await fetch('/icon-192.png'); await fetch('/icon-192.png'); }");
        await page.WaitForTimeoutAsync(3000);

        var answer = await Ask(page);
        answer.TryGetProperty("offlineMonth", out _).ShouldBeFalse();
        answer.TryGetProperty("offlineLaunches", out _).ShouldBeFalse();
        answer.TryGetProperty("cacheServed", out _).ShouldBeFalse();

        var meta = await page.EvaluateAsync<string[]>(
            $"async () => (await (await caches.open('{MetaCache}')).keys()).map(r => new URL(r.url).pathname)");
        meta.ShouldNotContain(UseKey);

        // Even a stored value is not sent: the script never reads it.
        await page.EvaluateAsync(
            "() => localStorage.setItem('bd_pwa_use', JSON.stringify({ offlineMonth: '2026-03', offlineLaunches: 4, cacheServed: 9 }))");
        var (body, _) = await ReportFrom(page, () => page.ReloadAsync());

        body.TryGetProperty("offlineMonth", out _).ShouldBeFalse();
        body.TryGetProperty("offlineLaunches", out _).ShouldBeFalse();
        body.TryGetProperty("cacheServedCount", out _).ShouldBeFalse();
        // The stored value from when it was on is removed by the off script.
        (await page.EvaluateAsync<bool>("() => localStorage.getItem('bd_pwa_use') === null")).ShouldBeTrue();
    }

    /// <summary>A page on <paramref name="entry"/> whose worker has activated and taken control.</summary>
    private async Task<IPage> ControlledPage(string entry)
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        await page.GotoAsync(entry);
        await WaitForController(page);
        await Settle(page);
        return page;
    }

    private static Task WaitForController(IPage page) =>
        page.WaitForFunctionAsync(
            "() => navigator.serviceWorker.controller !== null", null, new() { Timeout = 20000 });

    /// <summary>Cache writes are fire and forget inside the worker, so give them a moment.</summary>
    private static Task Settle(IPage page) => page.WaitForTimeoutAsync(1500);

    /// <summary>The worker's answer to the shell-version question, as the client script asks it.</summary>
    /// <remarks>
    /// Returned as JSON text: an object handed back to .NET picks up Playwright's own "$id" key,
    /// which would fail the allowed-keys check for a reason the worker had nothing to do with.
    /// </remarks>
    private static async Task<JsonElement> Ask(IPage page)
    {
        var text = await page.EvaluateAsync<string>(
            """
            () => new Promise((resolve, reject) => {
              const channel = new MessageChannel();
              channel.port1.onmessage = (e) => resolve(JSON.stringify(e.data));
              navigator.serviceWorker.controller.postMessage({ type: 'shell-version' }, [channel.port2]);
              setTimeout(() => reject(new Error('the worker did not answer')), 5000);
            })
            """);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> StoredRecord(IPage page)
    {
        var text = await page.EvaluateAsync<string?>(
            $$"""
            async () => {
              const r = await (await caches.open('{{MetaCache}}')).match(new URL('{{UseKey}}', location.origin).href);
              return r ? r.text() : null;
            }
            """);
        text.ShouldNotBeNull();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<(JsonElement Body, int Status)> ReportFrom(IPage page, Func<Task> action)
    {
        var response = await page.RunAndWaitForResponseAsync(
            action,
            r => r.Request.Method == "POST" && new Uri(r.Url).AbsolutePath == Report);

        return (JsonDocument.Parse(response.Request.PostData!).RootElement.Clone(), response.Status);
    }
}
