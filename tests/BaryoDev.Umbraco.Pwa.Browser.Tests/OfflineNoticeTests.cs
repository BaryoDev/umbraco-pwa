using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The notice shown while the browser reports that it is offline.
/// </summary>
/// <remarks>
/// The fixture site turns the notice on, because it is off by default. Going offline uses
/// Playwright's <c>SetOfflineAsync</c>, which fires the real window events. The off state and the
/// load-time state rewrite the served script or stub <c>navigator.onLine</c> on a page with no worker.
/// </remarks>
[Collection(LiveSiteCollection.Name)]
public class OfflineNoticeTests
{
    private const string Notice = "#bd-pwa-offline";
    private const string UpdateNotice = "#bd-pwa-update";

    private const string Shell =
        "<!doctype html><title>shell</title>"
        + "<script src=\"/baryodev-pwa.js\" defer></script><p>shell</p>";

    private readonly LiveSiteFixture _site;

    public OfflineNoticeTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task The_notice_appears_when_the_browser_goes_offline()
    {
        var page = await LoadedPage(LiveSiteFixture.EntryPage);
        (await page.Locator(Notice).CountAsync()).ShouldBe(0);

        await page.Context.SetOfflineAsync(true);

        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });
        (await page.Locator(Notice).GetAttributeAsync("role")).ShouldBe("status");
        (await page.Locator(Notice).InnerTextAsync())
            .ShouldContain("You are offline. Some pages may not load until the connection is back.");
        (await page.Locator($"{Notice} button").CountAsync()).ShouldBe(1);
        (await page.Locator($"{Notice} button[aria-label='Dismiss']").CountAsync()).ShouldBe(1);
        (await page.Locator(Notice).CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task The_notice_disappears_when_the_connection_returns()
    {
        var page = await LoadedPage(LiveSiteFixture.EntryPage);
        await page.Context.SetOfflineAsync(true);
        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });

        await page.Context.SetOfflineAsync(false);

        await page.Locator(Notice).WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 5000 });
    }

    [Fact]
    public async Task The_notice_is_never_shown_twice()
    {
        var page = await LoadedPage(LiveSiteFixture.EntryPage);

        await page.Context.SetOfflineAsync(true);
        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });
        await page.EvaluateAsync("() => window.dispatchEvent(new Event('offline'))");

        (await page.Locator(Notice).CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task The_notice_appears_at_load_when_the_browser_is_already_offline()
    {
        var page = await StubbedPage(script => script, offlineAtLoad: true);

        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });
        (await page.Locator(Notice).CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Dismissing_removes_the_notice()
    {
        var page = await LoadedPage(LiveSiteFixture.EntryPage);
        await page.Context.SetOfflineAsync(true);
        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });

        await page.Locator($"{Notice} button[aria-label='Dismiss']").ClickAsync();

        (await page.Locator(Notice).CountAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData("/umbraco/client-shell")]
    [InlineData("/Umbraco/client-shell")]
    public async Task The_notice_stays_away_under_a_hidden_path(string path)
    {
        var page = await LoadedPage(LiveSiteFixture.EntryPage);
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath.EndsWith("/client-shell", StringComparison.Ordinal),
            route => route.FulfillAsync(new() { ContentType = "text/html", Body = Shell }));
        await page.GotoAsync(path);
        await page.WaitForFunctionAsync(
            "() => localStorage.getItem('bd_pwa_device') !== null", null, new() { Timeout = 10000 });

        await page.Context.SetOfflineAsync(true);
        await page.WaitForTimeoutAsync(1000);

        (await page.Locator(Notice).CountAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task The_notice_shows_when_enabled_and_does_not_appear_when_off_as_by_default(bool enabled, int expected)
    {
        var page = await StubbedPage(
            script => script.Replace(
                "var OFFLINE_NOTICE = true;", $"var OFFLINE_NOTICE = {(enabled ? "true" : "false")};"),
            offlineAtLoad: false);

        await page.EvaluateAsync("() => window.dispatchEvent(new Event('offline'))");
        await page.WaitForTimeoutAsync(1000);

        // The script ran in both cases, so a zero is the switch and not a script that failed to load.
        (await page.EvaluateAsync<string?>("() => localStorage.getItem('bd_pwa_device')"))
            .ShouldNotBeNullOrWhiteSpace();
        (await page.Locator(Notice).CountAsync()).ShouldBe(expected);
    }

    [Fact]
    public async Task The_notice_does_not_overlap_the_update_notice()
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        await page.GotoAsync(LiveSiteFixture.EntryPage);
        await page.WaitForFunctionAsync(
            "() => navigator.serviceWorker.controller !== null", null, new() { Timeout = 20000 });
        await page.ReloadAsync();
        await page.EvaluateAsync(
            """
            async () => {
              const changed = new Promise((resolve, reject) => {
                navigator.serviceWorker.addEventListener('controllerchange', resolve, { once: true });
                setTimeout(() => reject(new Error('the new worker never took over')), 20000);
              });
              await navigator.serviceWorker.register('/sw.js?v=2', { scope: '/' });
              await changed;
            }
            """);
        await page.Locator(UpdateNotice).WaitForAsync(new() { Timeout = 5000 });

        await page.Context.SetOfflineAsync(true);
        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });

        var update = await page.Locator(UpdateNotice).BoundingBoxAsync();
        var offline = await page.Locator(Notice).BoundingBoxAsync();
        update.ShouldNotBeNull();
        offline.ShouldNotBeNull();

        var apart = update.Y + update.Height <= offline.Y || offline.Y + offline.Height <= update.Y;
        apart.ShouldBeTrue("the offline notice and the update notice should not overlap");
    }

    /// <summary>A page that has loaded the script while online.</summary>
    private async Task<IPage> LoadedPage(string path)
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        await page.GotoAsync(path);
        await page.WaitForFunctionAsync(
            "() => localStorage.getItem('bd_pwa_device') !== null", null, new() { Timeout = 10000 });
        return page;
    }

    /// <summary>
    /// A shell page on a context with no worker, running a rewritten copy of the served script,
    /// optionally with <c>navigator.onLine</c> already false before the script runs.
    /// </summary>
    private async Task<IPage> StubbedPage(Func<string, string> rewrite, bool offlineAtLoad)
    {
        _site.EnableNetwork();
        using var http = new HttpClient();
        var script = await http.GetStringAsync(_site.BaseUrl + "/baryodev-pwa.js");
        script.ShouldContain("var OFFLINE_NOTICE = true;");
        script = rewrite(script);

        var context = await _site.Browser.NewContextAsync(new()
        {
            BaseURL = _site.BaseUrl,
            ServiceWorkers = ServiceWorkerPolicy.Block,
        });
        if (offlineAtLoad)
        {
            await context.AddInitScriptAsync(
                "Object.defineProperty(Navigator.prototype, 'onLine', { get: () => false });");
        }

        var page = await context.NewPageAsync();
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath.EndsWith("/client-shell", StringComparison.Ordinal),
            route => route.FulfillAsync(new() { ContentType = "text/html", Body = Shell }));
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath == "/baryodev-pwa.js",
            route => route.FulfillAsync(new() { ContentType = "application/javascript", Body = script }));
        await page.GotoAsync("/client-shell");
        return page;
    }
}
