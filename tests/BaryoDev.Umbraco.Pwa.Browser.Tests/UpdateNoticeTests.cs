using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The notice shown when a new worker takes over a page that was already open.
/// </summary>
/// <remarks>
/// The update is real: a second script URL is registered for the same scope, so the browser
/// installs a new worker, which skips waiting and claims the page exactly as a deploy would.
/// The fixture site turns the notice on, because it is off by default. The off state has no
/// real-worker test: the constant in the served script is rewritten and the controller is stubbed.
/// </remarks>
[Collection(LiveSiteCollection.Name)]
public class UpdateNoticeTests
{
    private const string Notice = "#bd-pwa-update";

    private const string Shell =
        "<!doctype html><title>shell</title>"
        + "<script src=\"/baryodev-pwa.js\" defer></script><p>shell</p>";

    private readonly LiveSiteFixture _site;

    public UpdateNoticeTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task The_notice_appears_when_a_new_worker_takes_over_a_controlled_page()
    {
        var page = await ControlledPage(LiveSiteFixture.EntryPage);

        await Update(page);

        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });
        (await page.Locator(Notice).GetAttributeAsync("role")).ShouldBe("status");
        (await page.Locator(Notice).InnerTextAsync()).ShouldContain("A new version is available.");
        (await page.Locator($"{Notice} button:not([aria-label='Dismiss'])").InnerTextAsync()).ShouldBe("Reload");
        (await page.Locator(Notice).CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Nothing_reloads_until_the_button_is_clicked()
    {
        var page = await ControlledPage(LiveSiteFixture.EntryPage);
        await page.EvaluateAsync("() => { window.bdStillHere = true; }");

        await Update(page);
        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });
        await page.WaitForTimeoutAsync(1500);

        (await page.EvaluateAsync<bool>("() => window.bdStillHere === true")).ShouldBeTrue();

        await page.RunAndWaitForNavigationAsync(
            () => page.Locator($"{Notice} button:not([aria-label='Dismiss'])").ClickAsync(),
            new() { Timeout = 10000 });

        (await page.EvaluateAsync<bool>("() => window.bdStillHere === true")).ShouldBeFalse();
    }

    [Fact]
    public async Task Dismissing_removes_the_notice_without_reloading()
    {
        var page = await ControlledPage(LiveSiteFixture.EntryPage);
        await page.EvaluateAsync("() => { window.bdStillHere = true; }");
        await Update(page);
        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });

        var dismiss = page.Locator($"{Notice} button[aria-label='Dismiss']");
        (await dismiss.CountAsync()).ShouldBe(1);
        await dismiss.ClickAsync();
        await page.WaitForTimeoutAsync(1000);

        (await page.Locator(Notice).CountAsync()).ShouldBe(0);
        (await page.EvaluateAsync<bool>("() => window.bdStillHere === true")).ShouldBeTrue();
    }

    [Fact]
    public async Task The_notice_does_not_overlap_the_install_banner()
    {
        var page = await ControlledPage(LiveSiteFixture.EntryPage);
        await page.EvaluateAsync(
            """
            () => {
              const event = new Event('beforeinstallprompt', { cancelable: true });
              event.prompt = () => Promise.resolve();
              event.userChoice = Promise.resolve({ outcome: 'accepted' });
              window.dispatchEvent(event);
            }
            """);
        await page.Locator("#bd-pwa-install").WaitForAsync(new() { Timeout = 5000 });
        await Update(page);
        await page.Locator(Notice).WaitForAsync(new() { Timeout = 5000 });

        var banner = await page.Locator("#bd-pwa-install").BoundingBoxAsync();
        var notice = await page.Locator(Notice).BoundingBoxAsync();
        banner.ShouldNotBeNull();
        notice.ShouldNotBeNull();

        var apart = notice.Y + notice.Height <= banner.Y || banner.Y + banner.Height <= notice.Y;
        apart.ShouldBeTrue("the notice and the install banner should not overlap");
    }

    [Fact]
    public async Task The_notice_never_appears_on_the_first_install()
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        await page.GotoAsync(LiveSiteFixture.EntryPage);

        // clients.claim gives this uncontrolled page its first controller. That is not an update.
        await page.WaitForFunctionAsync(
            "() => navigator.serviceWorker.controller !== null", null, new() { Timeout = 20000 });
        await page.WaitForTimeoutAsync(1000);

        (await page.Locator(Notice).CountAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineData("/umbraco/client-shell")]
    [InlineData("/Umbraco/client-shell")]
    public async Task The_notice_stays_away_under_a_hidden_path(string path)
    {
        var page = await ControlledPage(LiveSiteFixture.EntryPage);
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath.EndsWith("/client-shell", StringComparison.Ordinal),
            route => route.FulfillAsync(new() { ContentType = "text/html", Body = Shell }));
        await page.GotoAsync(path);
        (await page.EvaluateAsync<bool>("() => navigator.serviceWorker.controller !== null"))
            .ShouldBeTrue();

        await Update(page);
        await page.WaitForTimeoutAsync(1000);

        (await page.Locator(Notice).CountAsync()).ShouldBe(0);
        // The script ran here, so the notice is missing because it was suppressed.
        (await page.EvaluateAsync<string?>("() => localStorage.getItem('bd_pwa_device')"))
            .ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task The_notice_shows_when_enabled_and_does_not_appear_when_off_as_by_default(bool enabled, int expected)
    {
        _site.EnableNetwork();
        using var http = new HttpClient();
        var script = await http.GetStringAsync(_site.BaseUrl + "/baryodev-pwa.js");
        script.ShouldContain("var UPDATE_NOTICE = true;");
        script = script.Replace(
            "var UPDATE_NOTICE = true;", $"var UPDATE_NOTICE = {(enabled ? "true" : "false")};");

        var context = await _site.Browser.NewContextAsync(new()
        {
            BaseURL = _site.BaseUrl,
            ServiceWorkers = ServiceWorkerPolicy.Block,
        });
        await context.AddInitScriptAsync(
            "Object.defineProperty(navigator.serviceWorker, 'controller', { get: () => ({}) });");
        var page = await context.NewPageAsync();
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath.EndsWith("/client-shell", StringComparison.Ordinal),
            route => route.FulfillAsync(new() { ContentType = "text/html", Body = Shell }));
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath == "/baryodev-pwa.js",
            route => route.FulfillAsync(new() { ContentType = "application/javascript", Body = script }));
        await page.GotoAsync("/client-shell");

        await page.EvaluateAsync(
            "() => navigator.serviceWorker.dispatchEvent(new Event('controllerchange'))");
        await page.WaitForTimeoutAsync(1000);

        // The script ran in both cases, so a zero is the switch and not a script that failed to load.
        (await page.EvaluateAsync<string?>("() => localStorage.getItem('bd_pwa_device')"))
            .ShouldNotBeNullOrWhiteSpace();
        (await page.Locator(Notice).CountAsync()).ShouldBe(expected);
    }

    /// <summary>A page that loaded with a controller already in place.</summary>
    private async Task<IPage> ControlledPage(string path)
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        await page.GotoAsync(path);
        await page.WaitForFunctionAsync(
            "() => navigator.serviceWorker.controller !== null", null, new() { Timeout = 20000 });
        await page.ReloadAsync();
        (await page.EvaluateAsync<bool>("() => navigator.serviceWorker.controller !== null"))
            .ShouldBeTrue("the reloaded page should already be controlled");
        return page;
    }

    /// <summary>Registers a different script URL for the scope, which the browser treats as an update.</summary>
    private static Task Update(IPage page) =>
        page.EvaluateAsync(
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
}
