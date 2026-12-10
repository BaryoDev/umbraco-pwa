using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The worker's periodic sync handler, run in the real worker.
/// </summary>
/// <remarks>
/// The event is delivered through the DevTools protocol: <c>ServiceWorker.dispatchPeriodicSyncEvent</c>
/// takes the registration id that <c>ServiceWorker.workerRegistrationUpdated</c> reports. That is what
/// the browser's own Application panel does, so no production message handler exists for tests.
/// </remarks>
[Collection(LiveSiteCollection.Name)]
public class ContentSyncBehaviourTests
{
    private const string Tag = "baryodev-pwa-content";
    private const string MetaCache = "browsertest-meta";
    private const string ChangesPath = "/umbraco/pwa/api/changes";
    private const string ProbePath = "/umbraco/sync-probe";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    private readonly LiveSiteFixture _site;

    public ContentSyncBehaviourTests(LiveSiteFixture site) => _site = site;

    private sealed record Worker(IPage Page, ICDPSession Cdp, string RegistrationId);

    [Fact]
    public async Task The_first_sync_makes_one_changes_request_caches_nothing_and_stores_a_mark()
    {
        await Prepare();
        var worker = await Start("/sw.js");
        var before = await ShellKeys(worker.Page);
        await ResetHits();

        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) is not null);

        (await Hits(ChangesPath)).ShouldBe(1);
        (await ShellKeys(worker.Page)).ShouldBe(before, ignoreOrder: true);
    }

    [Fact]
    public async Task After_a_publish_the_next_sync_caches_that_page_and_moves_the_mark()
    {
        await Prepare();
        var worker = await Start("/sw.js");

        await Dispatch(worker);
        string? first = null;
        await WaitFor(async () => (first = await Mark(worker.Page)) is not null);
        var before = await ShellKeys(worker.Page);

        await Task.Delay(100);
        var name = "pwa-sync-" + Guid.NewGuid().ToString("N")[..8];
        var url = await Publish(name);
        await WaitUntilListed(first!, url);

        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) != first);

        var added = (await ShellKeys(worker.Page)).Except(before).ToList();
        added.ShouldBe(new[] { url });

        _site.DisableNetwork();
        try
        {
            await worker.Page.GotoAsync(url);
            (await worker.Page.ContentAsync()).ShouldContain("sync page " + name);
        }
        finally
        {
            _site.EnableNetwork();
        }
    }

    [Fact]
    public async Task A_page_that_answers_500_leaves_the_mark_unchanged_and_the_next_run_retries()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");

        await StubUrls("/sync-stub/a");
        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-1");

        await StubUrls("/sync-stub/flaky", "/sync-stub/b");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/b"));
        await Task.Delay(1000);

        // The public page is stored while the failing one holds the mark back as a pending batch.
        (await ShellKeys(worker.Page)).ShouldContain("/sync-stub/b");
        (await ShellKeys(worker.Page)).ShouldNotContain("/sync-stub/flaky");
        (await Mark(worker.Page)).ShouldBe("stub-1");
        (await Pending(worker.Page)).ShouldBe(new[] { "/sync-stub/flaky" });
        (await StubSince()).ShouldBe(new[] { "", "stub-1" });

        await StubState(1, flaky: false);
        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-2");
        (await ShellKeys(worker.Page)).ShouldContain("/sync-stub/flaky");
        (await Pending(worker.Page)).ShouldBeNull();
        (await StubSince()).ShouldBe(new[] { "", "stub-1" });
    }

    [Fact]
    public async Task A_page_republished_while_a_batch_is_pending_is_fetched_again_after_the_batch_finishes()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");
        await Seed(worker);

        await StubUrls("/sync-stub/mutable", "/sync-stub/flaky");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/mutable"));
        await WaitFor(async () => (await Pending(worker.Page)) is not null);
        (await CachedBody(worker.Page, "/sync-stub/mutable")).ShouldContain("mutable version 1");

        // The page is republished and the failing one recovers. The endpoint is not asked in run 2.
        await StubState(2, flaky: false);
        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-2");
        (await StubSince()).ShouldBe(new[] { "", "stub-1" });
        (await CachedBody(worker.Page, "/sync-stub/mutable")).ShouldContain("mutable version 1");

        // The next request carries the target mark and lists the republished page again.
        await StubUrls("/sync-stub/mutable");
        await Dispatch(worker);
        await WaitFor(async () => (await StubSince()).Length == 3);
        await WaitFor(async () => (await CachedBody(worker.Page, "/sync-stub/mutable")).Contains("mutable version 2"));
        (await StubSince()).ShouldBe(new[] { "", "stub-1", "stub-2" });
    }

    [Fact]
    public async Task A_page_the_browser_http_cache_holds_is_still_fetched_from_the_server_on_every_sync()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");

        await StubUrls("/sync-stub/cached");
        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-1");
        (await CachedBody(worker.Page, "/sync-stub/cached")).ShouldContain("cached body 1");

        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-2");
        (await CachedBody(worker.Page, "/sync-stub/cached")).ShouldContain("cached body 2");
    }

    [Fact]
    public async Task A_url_under_a_skipped_path_or_off_the_site_is_not_fetched_while_a_public_page_is()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");
        await ResetHits();

        await StubUrls(ProbePath, "//evil.example/x", "https://evil.example/y", "/sync-stub/c");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/c"));
        await WaitFor(async () => await Mark(worker.Page) == "stub-1");

        (await Hits(ProbePath)).ShouldBe(0);
        (await ShellKeys(worker.Page)).ShouldNotContain(ProbePath);
        (await Hits("/sync-stub/c")).ShouldBe(1);
    }

    [Fact]
    public async Task A_private_page_and_a_page_varying_on_cookie_are_not_cached_while_a_public_page_is()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");

        await StubUrls("/sync-stub/private", "/sync-stub/vary", "/sync-stub/public");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/public"));
        await WaitFor(async () => await Mark(worker.Page) == "stub-1");

        var keys = await ShellKeys(worker.Page);
        keys.ShouldNotContain("/sync-stub/private");
        keys.ShouldNotContain("/sync-stub/vary");
    }

    [Fact]
    public async Task A_synced_page_is_fetched_without_the_browsers_cookies()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");
        await worker.Page.Context.AddCookiesAsync(new[]
        {
            new Cookie { Name = "member", Value = "secret", Url = _site.BaseUrl },
        });

        await StubUrls("/sync-stub/cookie");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/cookie"));

        var body = await CachedBody(worker.Page, "/sync-stub/cookie");
        body.ShouldContain("cookie header: []");
        body.ShouldNotContain("secret");
    }

    [Fact]
    public async Task A_page_over_one_megabyte_is_not_cached_and_the_mark_still_moves()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");

        await StubUrls("/sync-stub/big", "/sync-stub/small");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/small"));
        await WaitFor(async () => await Mark(worker.Page) == "stub-1");

        (await ShellKeys(worker.Page)).ShouldNotContain("/sync-stub/big");
    }

    [Fact]
    public async Task A_run_over_four_megabytes_keeps_the_mark_and_the_pending_page_finishes_on_the_next_run()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");
        await Seed(worker);
        await ResetHits();

        await StubUrls("/sync-stub/fat-1", "/sync-stub/fat-2", "/sync-stub/fat-3", "/sync-stub/fat-4", "/sync-stub/fat-5");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/fat-4"));
        await Task.Delay(1500);

        (await ShellKeys(worker.Page)).ShouldNotContain("/sync-stub/fat-5");
        (await Mark(worker.Page)).ShouldBe("stub-1");

        (await Pending(worker.Page)).ShouldBe(new[] { "/sync-stub/fat-5" });

        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-2");
        (await ShellKeys(worker.Page)).ShouldContain("/sync-stub/fat-5");
        (await StubSince()).ShouldBe(new[] { "", "stub-1" });
        foreach (var n in new[] { "fat-1", "fat-2", "fat-3", "fat-4" })
            (await Hits("/sync-stub/" + n)).ShouldBe(1);
    }

    [Fact]
    public async Task A_page_within_one_megabyte_that_does_not_fit_in_what_is_left_stops_the_run_and_is_cached_by_the_next()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");
        await Seed(worker);

        // chunk-5 has no Content-Length and is about 900 KB, with about 600 KB of the run left.
        await StubUrls("/sync-stub/fat-1", "/sync-stub/fat-2", "/sync-stub/fat-3", "/sync-stub/fat-4", "/sync-stub/chunk-5");
        await Dispatch(worker);
        await WaitFor(async () => (await Pending(worker.Page)) is not null);

        (await ShellKeys(worker.Page)).ShouldNotContain("/sync-stub/chunk-5");
        (await Mark(worker.Page)).ShouldBe("stub-1");
        (await Pending(worker.Page)).ShouldBe(new[] { "/sync-stub/chunk-5" });

        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-2");
        (await ShellKeys(worker.Page)).ShouldContain("/sync-stub/chunk-5");
    }

    [Fact]
    public async Task A_page_over_one_megabyte_is_settled_even_when_little_of_the_run_is_left()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");

        await StubUrls("/sync-stub/fat-1", "/sync-stub/fat-2", "/sync-stub/fat-3", "/sync-stub/fat-4", "/sync-stub/big");
        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-1");

        (await ShellKeys(worker.Page)).ShouldNotContain("/sync-stub/big");
        (await ShellKeys(worker.Page)).ShouldContain("/sync-stub/fat-4");
        (await Pending(worker.Page)).ShouldBeNull();
    }

    [Fact]
    public async Task A_page_answering_429_leaves_the_mark_unchanged_while_a_public_page_is_cached()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");
        await Seed(worker);
        await ResetHits();

        await StubUrls("/sync-stub/busy", "/sync-stub/after");
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/after"));
        await Task.Delay(1000);

        (await ShellKeys(worker.Page)).ShouldNotContain("/sync-stub/busy");
        (await Mark(worker.Page)).ShouldBe("stub-1");

        (await Pending(worker.Page)).ShouldBe(new[] { "/sync-stub/busy" });

        await Dispatch(worker);
        await Task.Delay(1500);

        // The batch is pending, so the endpoint is not asked and the finished page is not fetched again.
        (await StubSince()).ShouldBe(new[] { "", "stub-1" });
        (await Mark(worker.Page)).ShouldBe("stub-1");
        (await Hits("/sync-stub/after")).ShouldBe(1);
    }

    [Fact]
    public async Task A_list_longer_than_the_worker_page_cap_leaves_the_mark_unchanged()
    {
        await StubReset();
        var worker = await Start("/sync-stub-sw.js");
        await Seed(worker);

        // The test site's cap is the default of 20.
        await StubUrls(Enumerable.Range(1, 21).Select(i => "/sync-stub/p" + i).ToArray());
        await Dispatch(worker);
        await WaitFor(async () => (await ShellKeys(worker.Page)).Contains("/sync-stub/p20"));
        await Task.Delay(1000);

        (await ShellKeys(worker.Page)).ShouldNotContain("/sync-stub/p21");
        (await Mark(worker.Page)).ShouldBe("stub-1");
    }

    [Fact]
    public async Task With_content_sync_off_the_event_does_nothing_and_no_request_is_made()
    {
        await Prepare();
        var off = await Start("/sync-off-sw.js");
        await ResetHits();

        await Dispatch(off);
        await Task.Delay(2500);

        (await Hits(ChangesPath)).ShouldBe(0);
        (await Mark(off.Page)).ShouldBeNull();

        // The same event reaches a worker with the feature on, so the silence above is the worker's.
        var on = await Start("/sw.js");
        await Dispatch(on);
        await WaitFor(async () => await Mark(on.Page) is not null);
        (await Hits(ChangesPath)).ShouldBe(1);
    }

    private async Task<Worker> Start(string script)
    {
        _site.EnableNetwork();
        var page = await _site.NewPageAsync();
        var cdp = await page.Context.NewCDPSessionAsync(page);

        string? id = null;
        cdp.Event("ServiceWorker.workerRegistrationUpdated").OnEvent += (_, e) =>
        {
            if (e is null) return;
            foreach (var r in e.Value.GetProperty("registrations").EnumerateArray())
            {
                if (r.GetProperty("isDeleted").GetBoolean()) continue;
                if (!r.GetProperty("scopeURL").GetString()!.StartsWith(_site.BaseUrl)) continue;
                id = r.GetProperty("registrationId").GetString();
            }
        };
        await cdp.SendAsync("ServiceWorker.enable");

        // A page with no client script, so only the worker under test is registered.
        await page.GotoAsync("/icon-192.png");
        await page.EvaluateAsync(
            "async (u) => { await navigator.serviceWorker.register(u); await navigator.serviceWorker.ready; }",
            script);
        await page.WaitForFunctionAsync(
            "() => navigator.serviceWorker.controller !== null", null, new() { Timeout = 20000 });
        await WaitFor(() => Task.FromResult(id is not null));

        return new Worker(page, cdp, id!);
    }

    // Stores a first mark so a later "unchanged" is distinguishable from "never written".
    private async Task Seed(Worker worker)
    {
        await StubUrls("/sync-stub/seed");
        await Dispatch(worker);
        await WaitFor(async () => await Mark(worker.Page) == "stub-1");
    }

    private static Task<string> CachedBody(IPage page, string path) =>
        page.EvaluateAsync<string>(
            "async ([n, p]) => await (await (await caches.open(n)).match(new URL(p, location.origin).href)).text()",
            new[] { LiveSiteFixture.ShellCache, path });

    private Task Dispatch(Worker worker) =>
        worker.Cdp.SendAsync(
            "ServiceWorker.dispatchPeriodicSyncEvent",
            new Dictionary<string, object>
            {
                ["origin"] = _site.BaseUrl,
                ["registrationId"] = worker.RegistrationId,
                ["tag"] = Tag,
            });

    private static async Task WaitFor(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(200);
        }

        (await condition()).ShouldBeTrue("the condition was not met in time");
    }

    private static Task<string[]> ShellKeys(IPage page) =>
        page.EvaluateAsync<string[]>(
            "async (n) => (await (await caches.open(n)).keys()).map((r) => new URL(r.url).pathname)",
            LiveSiteFixture.ShellCache);

    private static Task<string?> Mark(IPage page) =>
        page.EvaluateAsync<string?>(
            $$"""
            async () => {
              const r = await (await caches.open('{{MetaCache}}')).match(new URL('/__baryodev-pwa-sync', location.origin).href);
              return r ? (await r.json()).mark : null;
            }
            """);

    private static async Task<string[]?> Pending(IPage page) =>
        await page.EvaluateAsync<string[]?>(
            $$"""
            async () => {
              const r = await (await caches.open('{{MetaCache}}')).match(new URL('/__baryodev-pwa-sync', location.origin).href);
              return r ? ((await r.json()).pending ?? null) : null;
            }
            """);

    private async Task StubState(int version, bool flaky) =>
        (await Http.PostAsync(
            $"{_site.BaseUrl}/test-hooks/stub-state?version={version}&flaky={(flaky ? "true" : "false")}",
            null)).EnsureSuccessStatusCode();

    private async Task Prepare() => (await Http.PostAsync(_site.BaseUrl + "/test-hooks/prepare", null)).EnsureSuccessStatusCode();

    private async Task<string> Publish(string name)
    {
        using var response = await Http.PostAsync($"{_site.BaseUrl}/test-hooks/publish?name={name}", null);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("url").GetString()!;
    }

    // The URL cache catches up as a publish completes, so a sync run before then would find nothing.
    private async Task WaitUntilListed(string mark, string url)
    {
        await WaitFor(async () =>
        {
            var body = await Http.GetStringAsync(
                $"{_site.BaseUrl}{ChangesPath}?since={Uri.EscapeDataString(mark)}");
            return JsonDocument.Parse(body).RootElement.GetProperty("urls").EnumerateArray()
                .Any(u => u.GetString() == url);
        });
    }

    private async Task<int> Hits(string path)
    {
        var body = await Http.GetStringAsync($"{_site.BaseUrl}/test-hooks/hits?path={Uri.EscapeDataString(path)}");
        return JsonDocument.Parse(body).RootElement.GetProperty("count").GetInt32();
    }

    private async Task ResetHits() =>
        (await Http.PostAsync(_site.BaseUrl + "/test-hooks/hits-reset", null)).EnsureSuccessStatusCode();

    private async Task StubReset() =>
        (await Http.PostAsync(_site.BaseUrl + "/test-hooks/stub-reset", null)).EnsureSuccessStatusCode();

    private async Task StubUrls(params string[] urls) =>
        (await Http.PostAsync(
            _site.BaseUrl + "/test-hooks/stub-urls?" + string.Join("&", urls.Select(u => "u=" + Uri.EscapeDataString(u))),
            null)).EnsureSuccessStatusCode();

    private async Task<string[]> StubSince() =>
        JsonSerializer.Deserialize<string[]>(await Http.GetStringAsync(_site.BaseUrl + "/test-hooks/stub-since"))!;
}
