using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The client registering, or removing, the periodic sync, run in the real client script.
/// </summary>
/// <remarks>
/// Headless Chromium has no installed apps and never grants periodic background sync, so the
/// display-mode query, the permission answer and the registration's <c>periodicSync</c> are stubbed
/// before the client runs, and the stubs record what the script asked of them. The fixture runs with
/// <c>MinIntervalHours</c> 6. The off client is served by the test site at /sync-off-client.js.
/// </remarks>
[Collection(LiveSiteCollection.Name)]
public class ContentSyncRegistrationTests
{
    private const string Tag = "baryodev-pwa-content";
    private const string Report = "/umbraco/pwa/api/report";
    private const long SixHoursMs = 6L * 60 * 60 * 1000;

    private const string Android =
        "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) "
        + "Chrome/140.0.0.0 Mobile Safari/537.36";

    private const string OffShell =
        "<!doctype html><title>shell</title>"
        + "<script src=\"/sync-off-client.js\" defer></script><p>shell</p>";

    private readonly LiveSiteFixture _site;

    public ContentSyncRegistrationTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task An_installed_app_with_permission_granted_registers_the_tag_with_the_configured_interval()
    {
        var page = await NewPage(installed: true, permission: "granted", hasPeriodicSync: true);

        await ReportFrom(page, () => page.GotoAsync(LiveSiteFixture.EntryPage));
        await page.WaitForFunctionAsync("() => window.__sync.register.length > 0");

        var log = await Log(page);
        log.GetProperty("register").GetArrayLength().ShouldBe(1);
        log.GetProperty("register")[0].GetProperty("tag").GetString().ShouldBe(Tag);
        log.GetProperty("register")[0].GetProperty("minInterval").GetInt64().ShouldBe(SixHoursMs);
        log.GetProperty("unregister").GetArrayLength().ShouldBe(0);
        log.GetProperty("invalidState").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task An_app_running_in_a_browser_tab_does_not_register_even_with_permission_granted()
    {
        var page = await NewPage(installed: false, permission: "granted", hasPeriodicSync: true);

        var (body, status) = await ReportFrom(page, () => page.GotoAsync(LiveSiteFixture.EntryPage));
        await SettleAfterWorker(page);

        status.ShouldBe(202);
        body.GetProperty("displayMode").GetString().ShouldBe("browser");
        var log = await Log(page);
        log.GetProperty("register").GetArrayLength().ShouldBe(0);
        log.GetProperty("queries").GetArrayLength().ShouldBe(0);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("prompt")]
    public async Task An_installed_app_without_granted_permission_asks_and_does_not_register(string permission)
    {
        var page = await NewPage(installed: true, permission, hasPeriodicSync: true);

        var (_, status) = await ReportFrom(page, () => page.GotoAsync(LiveSiteFixture.EntryPage));
        await page.WaitForFunctionAsync("() => window.__sync.queries.length > 0");
        await SettleAfterWorker(page);

        status.ShouldBe(202);
        var log = await Log(page);
        log.GetProperty("queries")[0].GetString().ShouldBe("periodic-background-sync");
        log.GetProperty("register").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task A_registration_without_periodicSync_raises_no_error_and_the_page_still_reports()
    {
        var page = await NewPage(installed: true, permission: "granted", hasPeriodicSync: false);
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);

        var (body, status) = await ReportFrom(page, () => page.GotoAsync(LiveSiteFixture.EntryPage));
        await SettleAfterWorker(page);

        status.ShouldBe(202);
        body.GetProperty("installed").GetBoolean().ShouldBeTrue();
        errors.ShouldBeEmpty();
        var log = await Log(page);
        log.GetProperty("register").GetArrayLength().ShouldBe(0);
        log.GetProperty("queries").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task With_the_option_off_a_registered_tag_is_unregistered_and_nothing_is_registered()
    {
        var page = await NewPage(installed: true, permission: "granted", hasPeriodicSync: true, tags: [Tag]);
        await RouteOffShell(page);

        var (_, status) = await ReportFrom(page, () => page.GotoAsync("/off-client-shell"));
        await page.WaitForFunctionAsync("() => window.__sync.unregister.length > 0");

        status.ShouldBe(202);
        var log = await Log(page);
        log.GetProperty("unregister").EnumerateArray().Select(e => e.GetString()).ShouldBe(new[] { Tag });
        log.GetProperty("register").GetArrayLength().ShouldBe(0);
        log.GetProperty("queries").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task With_the_option_off_and_no_tag_present_nothing_is_unregistered_or_registered()
    {
        var page = await NewPage(installed: true, permission: "granted", hasPeriodicSync: true, tags: ["other-tag"]);
        await RouteOffShell(page);

        var (_, status) = await ReportFrom(page, () => page.GotoAsync("/off-client-shell"));
        await page.WaitForFunctionAsync("() => window.__sync.getTags > 0");
        await SettleAfterWorker(page);

        status.ShouldBe(202);
        var log = await Log(page);
        log.GetProperty("unregister").GetArrayLength().ShouldBe(0);
        log.GetProperty("register").GetArrayLength().ShouldBe(0);
    }

    private async Task RouteOffShell(IPage page) =>
        await page.RouteAsync(
            url => new Uri(url).AbsolutePath == "/off-client-shell",
            route => route.FulfillAsync(new() { ContentType = "text/html", Body = OffShell }));

    private async Task<IPage> NewPage(
        bool installed, string permission, bool hasPeriodicSync, string[]? tags = null)
    {
        _site.EnableNetwork();
        var context = await _site.Browser.NewContextAsync(new()
        {
            BaseURL = _site.BaseUrl,
            UserAgent = Android,
        });

        var displayMode = installed ? "standalone" : "browser";
        var tagList = JsonSerializer.Serialize(tags ?? []);
        var periodicSync = hasPeriodicSync
            ? """
              get() {
                const reg = this;
                return {
                  register: (tag, options) => {
                    if (!reg.active) {
                      log.invalidState++;
                      return Promise.reject(new DOMException('No active worker', 'InvalidStateError'));
                    }
                    log.register.push({ tag, minInterval: options.minInterval });
                    return Promise.resolve();
                  },
                  unregister: tag => { log.unregister.push(tag); return Promise.resolve(); },
                  getTags: () => { log.getTags++; return Promise.resolve(tags.slice()); }
                };
              }
              """
            : "get() { return undefined; }";

        await context.AddInitScriptAsync(
            $$"""
            (() => {
              const log = { register: [], unregister: [], queries: [], getTags: 0, invalidState: 0 };
              window.__sync = log;
              const tags = {{tagList}};

              const realMatch = window.matchMedia.bind(window);
              window.matchMedia = query => {
                const asked = /^\(display-mode:\s*([a-z-]+)\)$/.exec(query);
                return asked ? { matches: asked[1] === '{{displayMode}}', media: query } : realMatch(query);
              };

              const realQuery = navigator.permissions.query.bind(navigator.permissions);
              navigator.permissions.query = descriptor => {
                if (descriptor && descriptor.name === 'periodic-background-sync') {
                  log.queries.push(descriptor.name);
                  return Promise.resolve({ state: '{{permission}}' });
                }
                return realQuery(descriptor);
              };

              Object.defineProperty(ServiceWorkerRegistration.prototype, 'periodicSync', {
                configurable: true,
                {{periodicSync}}
              });
            })();
            """);

        return await context.NewPageAsync();
    }

    private static async Task<JsonElement> Log(IPage page) =>
        (await page.EvaluateAsync<JsonElement>("() => JSON.parse(JSON.stringify(window.__sync))")).Clone();

    // The client acts once the registration resolves. Waiting for the worker to be ready, then a
    // moment more, is what makes "nothing was called" mean the script decided against it.
    private static async Task SettleAfterWorker(IPage page)
    {
        await page.EvaluateAsync(
            """
            async () => {
              const ready = navigator.serviceWorker.ready;
              const gaveUp = new Promise(resolve => setTimeout(resolve, 15000));
              await Promise.race([ready, gaveUp]);
            }
            """);
        await page.WaitForTimeoutAsync(1500);
    }

    private static async Task<(JsonElement Body, int Status)> ReportFrom(IPage page, Func<Task> action)
    {
        var response = await page.RunAndWaitForResponseAsync(
            action,
            r => r.Request.Method == "POST" && new Uri(r.Url).AbsolutePath == Report);

        return (JsonDocument.Parse(response.Request.PostData!).RootElement.Clone(), response.Status);
    }
}
