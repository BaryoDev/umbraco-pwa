using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// A content node chosen as the offline page, with the real worker in a real browser: the node is
/// served when a navigation fails offline, its stylesheet comes from the cache, and the default is
/// served again once the choice is cleared. The test site creates the node and writes the stored
/// row, because the settings API needs a backoffice token. The API itself is covered in the
/// integration tests.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public class OfflinePageNodeTests
{
    private const string NodeTitle = "Offline fixture page";
    private const string DefaultTitle = "PWA for Umbraco";
    private const string Stylesheet = "/offline-fixture.css";

    private readonly LiveSiteFixture _site;

    public OfflinePageNodeTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task A_chosen_content_page_is_served_offline_with_its_stylesheet_applied_from_the_cache()
    {
        var url = await Pick();
        try
        {
            var page = await Installed();

            var cached = await CacheKeys(page);
            cached.ShouldContain(url);
            cached.ShouldContain(Stylesheet);

            _site.DisableNetwork();
            try
            {
                await page.GotoAsync($"/a-page-nobody-has-opened-{Guid.NewGuid():N}");

                (await page.TitleAsync()).ShouldBe(NodeTitle);
                (await page.Locator("#offline-fixture").InnerTextAsync()).ShouldBe("Offline from content");
                (await page.EvalOnSelectorAsync<string>("body", "e => getComputedStyle(e).backgroundColor"))
                    .ShouldBe("rgb(12, 34, 56)");
            }
            finally
            {
                _site.EnableNetwork();
            }
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task Cross_origin_and_backoffice_assets_are_not_cached_and_a_failing_asset_does_not_break_install()
    {
        var url = await Pick();
        try
        {
            var page = await Installed();

            var cached = await CacheKeys(page);
            cached.ShouldContain(url);
            cached.ShouldContain(Stylesheet);
            cached.ShouldNotContain("/offline-fixture-cross.css");
            cached.ShouldNotContain("/umbraco/offline-fixture-backoffice.js");
            cached.ShouldNotContain("/offline-fixture-broken.css");

            var controlled = await page.EvaluateAsync<bool>("() => navigator.serviceWorker.controller !== null");
            controlled.ShouldBeTrue();
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task After_the_choice_is_cleared_a_new_install_serves_the_default_offline_page_again()
    {
        var url = await Pick();
        await Clear();
        await WaitForWorker(w => !w.Contains(url));

        var page = await Installed();

        var cached = await CacheKeys(page);
        cached.ShouldContain(LiveSiteFixture.Fallback);
        cached.ShouldNotContain(url);
        cached.ShouldNotContain(Stylesheet);

        _site.DisableNetwork();
        try
        {
            await page.GotoAsync($"/a-page-nobody-has-opened-{Guid.NewGuid():N}");

            (await page.TitleAsync()).ShouldBe(DefaultTitle);
        }
        finally
        {
            _site.EnableNetwork();
        }
    }

    [Fact]
    public async Task A_republished_page_reaches_an_installed_app_at_its_next_worker_update()
    {
        var url = await Pick();
        try
        {
            var page = await Installed();
            var before = await Revision();
            _site.DisableNetwork();
            try
            {
                await page.GotoAsync($"/a-page-nobody-has-opened-{Guid.NewGuid():N}");
                (await page.Locator("#offline-fixture").InnerTextAsync()).ShouldBe("Offline from content");
            }
            finally
            {
                _site.EnableNetwork();
            }

            var text = $"Republished {Guid.NewGuid():N}"[..20];
            using (var http = new HttpClient())
            {
                using var response = await http.PostAsync($"{_site.BaseUrl}/test-offline/republish?text={Uri.EscapeDataString(text)}", null);
                response.EnsureSuccessStatusCode();
            }

            await WaitForWorker(w => w.Contains("const NAV_FALLBACK_REV") && !w.Contains(before));

            await page.GotoAsync(LiveSiteFixture.EntryPage);
            await page.EvaluateAsync("async () => { const r = await navigator.serviceWorker.getRegistration(); await r.update(); }");
            var stored = "";
            for (var i = 0; i < 100 && !stored.Contains(text); i++)
            {
                await Task.Delay(100);
                stored = await page.EvaluateAsync<string>(
                    "async (u) => { const r = await caches.match(u); return r ? await r.text() : ''; }", url);
            }

            stored.ShouldContain(text);

            _site.DisableNetwork();
            try
            {
                await page.GotoAsync($"/a-page-nobody-has-opened-{Guid.NewGuid():N}");
                (await page.Locator("#offline-fixture").InnerTextAsync()).ShouldBe(text);
            }
            finally
            {
                _site.EnableNetwork();
            }
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task A_chosen_page_that_answers_with_a_redirect_is_not_stored_as_the_offline_page()
    {
        var url = await Pick();
        try
        {
            await SetRedirect(true);
            var page = await Installed();

            var cached = await CacheKeys(page);
            cached.ShouldNotContain(url);
            cached.ShouldNotContain("/test-offline/login");
            (await page.EvaluateAsync<bool>("() => navigator.serviceWorker.controller !== null")).ShouldBeTrue();

            await SetRedirect(false);
            page = await Installed();
            (await CacheKeys(page)).ShouldContain(url);
        }
        finally
        {
            await Clear();
        }
    }

    private async Task SetRedirect(bool on)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{_site.BaseUrl}/test-offline/redirect?on={(on ? "true" : "false")}", null);
        response.EnsureSuccessStatusCode();
    }

    private async Task<string> Revision()
    {
        using var http = new HttpClient();
        var worker = await http.GetStringAsync($"{_site.BaseUrl}/sw.js");
        var line = worker.Split('\n').Single(l => l.StartsWith("const NAV_FALLBACK_REV"));
        return line;
    }

    private async Task<string> Pick()
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{_site.BaseUrl}/test-offline/pick", null);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var url = body.GetProperty("url").GetString()!;
        url.ShouldStartWith("/");

        await WaitForWorker(w => w.Contains($"const NAV_FALLBACK = \"{url}\";"));
        return url;
    }

    private async Task Clear()
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{_site.BaseUrl}/test-offline/clear", null);
        response.EnsureSuccessStatusCode();
    }

    private async Task WaitForWorker(Func<string, bool> condition)
    {
        using var http = new HttpClient();
        var worker = await http.GetStringAsync($"{_site.BaseUrl}/sw.js");
        for (var i = 0; i < 100 && !condition(worker); i++)
        {
            await Task.Delay(100);
            worker = await http.GetStringAsync($"{_site.BaseUrl}/sw.js");
        }

        condition(worker).ShouldBeTrue("the worker never reached the expected state");
    }

    private async Task<IPage> Installed()
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        await page.GotoAsync(LiveSiteFixture.EntryPage);

        await page.EvaluateAsync(@"async () => {
            for (const r of await navigator.serviceWorker.getRegistrations()) await r.unregister();
            for (const k of await caches.keys()) await caches.delete(k);
        }");
        await page.ReloadAsync();

        await page.EvaluateAsync(@"async () => {
            await navigator.serviceWorker.register('/sw.js');
            await Promise.race([
                navigator.serviceWorker.ready,
                new Promise((_, reject) => setTimeout(() => reject(new Error('the worker never became ready')), 20000)),
            ]);
            if (navigator.serviceWorker.controller) return;
            await Promise.race([
                new Promise((resolve) => navigator.serviceWorker.addEventListener('controllerchange', resolve, { once: true })),
                new Promise((_, reject) => setTimeout(() => reject(new Error('the worker never took control')), 20000)),
            ]);
        }");

        await page.WaitForTimeoutAsync(1500);
        return page;
    }

    private static async Task<IReadOnlyList<string>> CacheKeys(IPage page) =>
        await page.EvaluateAsync<string[]>(@"async () => {
            const out = [];
            for (const name of await caches.keys()) {
                const cache = await caches.open(name);
                for (const request of await cache.keys()) out.push(new URL(request.url).pathname);
            }
            return out;
        }");
}
