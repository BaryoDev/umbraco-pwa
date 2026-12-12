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
            await SetMode("login");
            var page = await Installed();

            var cached = await CacheKeys(page);
            cached.ShouldNotContain(url);
            cached.ShouldNotContain("/test-offline/login");
            (await page.EvaluateAsync<bool>("() => navigator.serviceWorker.controller !== null")).ShouldBeTrue();

            await SetMode("");
            page = await Installed();
            (await CacheKeys(page)).ShouldContain(url);
        }
        finally
        {
            await Clear();
        }
    }

    [Theory]
    [InlineData("slash")]
    [InlineData("case")]
    public async Task A_chosen_page_that_answers_at_the_same_path_with_another_slash_or_case_is_still_stored(string mode)
    {
        var url = await Pick();
        try
        {
            await SetMode(mode);
            var page = await Installed();

            var cached = await CacheKeys(page);
            cached.ShouldContain(url);
            cached.ShouldNotContain("/test-offline/login");
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task A_refused_answer_deletes_the_copy_an_earlier_install_stored()
    {
        var url = await Pick();
        try
        {
            var page = await Installed();
            (await CacheKeys(page)).ShouldContain(url);

            await SetMode("login");
            await UpdateWorkerAfterRepublish(page, "Refused " + Guid.NewGuid().ToString("N")[..8]);

            (await CacheKeys(page)).ShouldNotContain(url);
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task A_network_failure_keeps_the_copy_an_earlier_install_stored()
    {
        var url = await Pick();
        try
        {
            var page = await Installed();
            (await CacheKeys(page)).ShouldContain(url);

            await SetMode("abort");
            await UpdateWorkerAfterRepublish(page, "Unreachable " + Guid.NewGuid().ToString("N")[..8]);

            (await CacheKeys(page)).ShouldContain(url);
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task Choosing_another_page_removes_the_previous_pages_copy_at_the_next_install()
    {
        var first = await Pick();
        try
        {
            var page = await Installed();
            (await CacheKeys(page)).ShouldContain(first);

            var second = await Pick(other: true);
            second.ShouldNotBe(first);
            await UpdateWorker(page);

            var cached = await CacheKeys(page);
            cached.ShouldContain(second);
            cached.ShouldNotContain(first);
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task A_page_that_stops_being_the_fallback_has_its_copy_removed_while_another_cached_page_stays()
    {
        var url = await Pick();
        try
        {
            var page = await Installed();
            (await CacheKeys(page)).ShouldContain(url);
            await PutInShell(page, "/another-cached-page", null);

            await Clear();
            await WaitForWorker(w => !w.Contains(url));
            await UpdateWorker(page);

            var cached = await CacheKeys(page);
            cached.ShouldNotContain(url);
            cached.ShouldContain("/another-cached-page");
            cached.ShouldContain(LiveSiteFixture.Fallback);
        }
        finally
        {
            await Clear();
        }
    }

    [Fact]
    public async Task A_variant_stored_under_Vary_Accept_is_removed_with_the_page_that_stops_being_the_fallback()
    {
        var url = await Pick();
        try
        {
            var page = await Installed();
            await PutInShell(page, url, "Accept");

            await Clear();
            await WaitForWorker(w => !w.Contains(url));
            await UpdateWorker(page);

            (await CacheKeys(page)).ShouldNotContain(url);
        }
        finally
        {
            await Clear();
        }
    }

    // A varied entry is keyed by a request that carries the header the response varies on.
    private static async Task PutInShell(IPage page, string path, string? vary) =>
        await page.EvaluateAsync(@"async ([p, vary]) => {
            const name = (await caches.keys()).find((k) => k.includes('-shell-'));
            const cache = await caches.open(name);
            const headers = vary ? { Vary: vary } : {};
            const request = vary ? new Request(p, { headers: { Accept: 'text/html' } }) : p;
            await cache.put(request, new Response('stored', { headers }));
        }", new object?[] { path, vary });

    private async Task SetMode(string mode)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{_site.BaseUrl}/test-offline/mode?value={mode}", null);
        response.EnsureSuccessStatusCode();
    }

    // Saves the page again so the worker text changes, waits for that, and lets the browser install it.
    private async Task UpdateWorkerAfterRepublish(IPage page, string text)
    {
        var before = await Revision();
        using (var http = new HttpClient())
        {
            using var response = await http.PostAsync($"{_site.BaseUrl}/test-offline/republish?text={Uri.EscapeDataString(text)}", null);
            response.EnsureSuccessStatusCode();
        }

        await WaitForWorker(w => w.Contains("const NAV_FALLBACK_REV") && !w.Contains(before));
        await UpdateWorker(page);
    }

    private async Task UpdateWorker(IPage page)
    {
        await page.GotoAsync(LiveSiteFixture.EntryPage);
        await page.EvaluateAsync(@"async () => {
            const r = await navigator.serviceWorker.getRegistration();
            await r.update();
            const w = r.installing || r.waiting;
            if (!w || w.state === 'activated') return;
            await Promise.race([
                new Promise((resolve) => w.addEventListener('statechange', () => { if (w.state === 'activated') resolve(); })),
                new Promise((resolve) => setTimeout(resolve, 15000)),
            ]);
        }");
        await page.WaitForTimeoutAsync(500);
    }

    // The value once the delayed rebuild that follows a change has run.
    private async Task<string> Revision()
    {
        await Task.Delay(2500);
        using var http = new HttpClient();
        var worker = await http.GetStringAsync($"{_site.BaseUrl}/sw.js");
        var line = worker.Split('\n').Single(l => l.StartsWith("const NAV_FALLBACK_REV"));
        return line;
    }

    private async Task<string> Pick(bool other = false)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{_site.BaseUrl}/test-offline/pick?other={(other ? "true" : "false")}", null);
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
