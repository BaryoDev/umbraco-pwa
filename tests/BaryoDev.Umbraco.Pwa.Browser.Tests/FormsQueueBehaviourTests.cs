using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// The offline forms queue, run in the real client and the real worker against a fake handler.
/// </summary>
/// <remarks>
/// A page goes offline with the context's offline switch, which is what makes <c>navigator.onLine</c>
/// false. The worker's sync event is delivered through the DevTools protocol:
/// <c>ServiceWorker.dispatchSyncEvent</c> takes the registration id that
/// <c>ServiceWorker.workerRegistrationUpdated</c> reports. Chromium may also fire the event itself
/// once the connection returns, which is harmless: replays are serialised and the second finds
/// nothing pending.
/// </remarks>
[Collection(FormsSiteCollection.Name)]
public class FormsQueueBehaviourTests
{
    private const string Tag = "pwa-forms";
    private const string Saved = "Saved on this device. Not sent yet.";
    private const string Sent = "Your earlier message was sent.";
    private const string NotSent = "Your message was not sent.";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(1) };

    private readonly FormsSiteFixture _site;

    public FormsQueueBehaviourTests(FormsSiteFixture site) => _site = site;

    private sealed record Session(IPage Page, ICDPSession Cdp, Func<string?> RegistrationId);

    [Fact]
    public async Task An_offline_submit_is_stored_and_the_page_says_it_is_saved_and_not_sent()
    {
        var s = await Open();

        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);

        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        var text = await s.Page.Locator("#contact + [role=status]").InnerTextAsync();
        text.ShouldNotContain("was sent");

        var items = await Items(s.Page);
        items.GetArrayLength().ShouldBe(1);
        items[0].GetProperty("state").GetString().ShouldBe("pending");
        items[0].GetProperty("formId").GetString().ShouldBe("contact");
        items[0].GetProperty("token").GetString().ShouldNotBeNullOrEmpty();
        items[0].GetProperty("values").GetProperty("name")[0].GetString().ShouldBe("Ada");
        (await CallCount()).ShouldBe(0);
    }

    [Fact]
    public async Task Passwords_autocomplete_off_fields_and_the_page_tokens_are_never_stored()
    {
        var s = await Open();

        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);

        var items = await Items(s.Page);
        var raw = items.GetRawText();
        raw.ShouldNotContain("hunter2-secret");
        raw.ShouldNotContain("memo-secret");
        raw.ShouldNotContain("antiforgery-secret");
        raw.ShouldNotContain("ufprt-secret");
        items[0].GetProperty("values").EnumerateObject().Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ShouldBe(new[] { "FormId", "email", "name" });
    }

    [Fact]
    public async Task Going_online_and_dispatching_the_sync_calls_the_handler_once_and_the_next_load_says_sent_once()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);

        await s.Page.Context.SetOfflineAsync(false);
        await DispatchSync(s);
        await WaitFor(async () => await CallCount() == 1);
        await WaitFor(async () => (await Items(s.Page))[0].GetProperty("state").GetString() == "sent");

        var calls = await Calls();
        calls.GetArrayLength().ShouldBe(1);
        calls[0].GetProperty("formId").GetString().ShouldBe("contact");
        calls[0].GetProperty("values").GetProperty("name")[0].GetString().ShouldBe("Ada");
        calls[0].GetProperty("values").TryGetProperty("password", out _).ShouldBeFalse();

        await s.Page.ReloadAsync();
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Sent);
        await WaitFor(async () => (await Items(s.Page)).GetArrayLength() == 0);

        await s.Page.ReloadAsync();
        await s.Page.WaitForTimeoutAsync(500);
        (await s.Page.Locator("#contact + [role=status]").InnerTextAsync()).ShouldBeEmpty();
        (await CallCount()).ShouldBe(1);
    }

    [Fact]
    public async Task Replaying_an_item_with_the_same_token_answers_duplicate_and_does_not_call_the_handler_again()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        var original = (await Items(s.Page))[0].Clone();
        original.GetProperty("token").GetString().ShouldNotBeNullOrEmpty();

        await s.Page.Context.SetOfflineAsync(false);
        await DispatchSync(s);
        await WaitFor(async () => (await Items(s.Page))[0].GetProperty("state").GetString() == "sent");
        (await CallCount()).ShouldBe(1);

        await PutItem(s.Page, original);
        await DispatchSync(s);
        await WaitFor(async () => (await Items(s.Page))[0].GetProperty("state").GetString() == "sent");

        var direct = await s.Page.EvaluateAsync<JsonElement>(
            """
            async (item) => {
              const r = await fetch('/umbraco/pwa/api/forms-sync', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ token: item.token, values: item.values })
              });
              return { status: r.status, body: await r.json() };
            }
            """,
            original);
        direct.GetProperty("status").GetInt32().ShouldBe(200);
        direct.GetProperty("body").GetProperty("status").GetString().ShouldBe("duplicate");
        (await CallCount()).ShouldBe(1);
    }

    [Fact]
    public async Task A_handler_answering_invalid_leaves_a_failed_item_and_the_next_load_shows_the_errors_and_fills_the_form()
    {
        var s = await Open();
        await SetMode("invalid");
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);

        await s.Page.Context.SetOfflineAsync(false);
        await DispatchSync(s);
        await WaitFor(async () => (await Items(s.Page))[0].GetProperty("state").GetString() == "failed");
        (await CallCount()).ShouldBe(1);

        await s.Page.ReloadAsync();
        var status = s.Page.Locator("#contact + [role=status]");
        await Expect(status).ToContainTextAsync(NotSent);
        await Expect(status).ToContainTextAsync("name: Name is not allowed");
        await Expect(status).ToContainTextAsync("email: Email is not valid");
        (await s.Page.InputValueAsync("#contact [name=name]")).ShouldBe("Ada");
        (await s.Page.InputValueAsync("#contact [name=email]")).ShouldBe("ada@example.com");
        (await s.Page.InputValueAsync("#contact [name=password]")).ShouldBeEmpty();
        (await Items(s.Page)).GetArrayLength().ShouldBe(1);

        await SetMode("accept");
        await s.Page.ReloadAsync();
        await s.Page.WaitForTimeoutAsync(500);
        (await Items(s.Page))[0].GetProperty("state").GetString().ShouldBe("failed");
        (await CallCount()).ShouldBe(1);
    }

    [Fact]
    public async Task Discard_removes_a_pending_item_and_its_status()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        var status = s.Page.Locator("#contact + [role=status]");
        await Expect(status).ToContainTextAsync(Saved);

        await status.GetByRole(AriaRole.Button, new() { Name = "Discard" }).ClickAsync();

        await WaitFor(async () => (await Items(s.Page)).GetArrayLength() == 0);
        await Expect(status).Not.ToContainTextAsync(Saved);
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("captcha")]
    public async Task A_form_with_a_file_input_or_a_captcha_posts_normally_offline_and_is_never_queued(string id)
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);

        var prevented = await Recorded(s.Page, id);

        prevented.ShouldBeFalse();
        (await s.Page.Locator($"#{id} + [role=status]").CountAsync()).ShouldBe(0);
        (await Items(s.Page)).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task An_online_submit_of_an_eligible_form_is_not_intercepted()
    {
        var s = await Open();

        var prevented = await Recorded(s.Page, "contact");

        prevented.ShouldBeFalse();
        (await Items(s.Page)).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Without_SyncManager_the_online_event_replays_the_queue_in_the_page()
    {
        var s = await Open(withoutSyncManager: true);
        (await s.Page.EvaluateAsync<string>("() => typeof SyncManager")).ShouldBe("undefined");

        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        (await s.Page.EvaluateAsync<string[]>(
            "async () => await (await navigator.serviceWorker.ready).sync.getTags()")).ShouldBeEmpty();
        (await CallCount()).ShouldBe(0);

        await s.Page.Context.SetOfflineAsync(false);

        await WaitFor(async () => await CallCount() == 1);
        await WaitFor(async () => (await Items(s.Page)).GetArrayLength() == 0 || (await Items(s.Page))[0].GetProperty("state").GetString() == "sent");
        await s.Page.ReloadAsync();
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Sent);
        (await CallCount()).ShouldBe(1);
    }

    [Fact]
    public async Task An_offline_submit_registers_the_pwa_forms_sync_tag()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);

        await WaitFor(async () => (await s.Page.EvaluateAsync<string[]>(
            "async () => await (await navigator.serviceWorker.ready).sync.getTags()")).SequenceEqual(new[] { Tag }));
    }

    private async Task<Session> Open(bool withoutSyncManager = false)
    {
        _site.EnableNetwork();
        await Http.PostAsync(_site.BaseUrl + "/test-hooks/forms/reset", null);

        var context = await _site.Browser.NewContextAsync(new() { BaseURL = _site.BaseUrl });
        if (withoutSyncManager) await context.AddInitScriptAsync("delete window.SyncManager;");
        var page = await context.NewPageAsync();
        var cdp = await context.NewCDPSessionAsync(page);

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

        await page.RunAndWaitForResponseAsync(
            () => page.GotoAsync("/forms-test"),
            r => r.Url.Contains("/forms-sync/token"));
        await page.EvaluateAsync("async () => { await navigator.serviceWorker.ready; }");
        await WaitFor(() => Task.FromResult(id is not null));
        // The token's answer is stored by a promise callback after the response arrives.
        await page.WaitForTimeoutAsync(300);

        return new Session(page, cdp, () => id);
    }

    private static async Task Submit(IPage page, string name = "Ada")
    {
        await page.FillAsync("#contact [name=name]", name);
        await page.FillAsync("#contact [name=email]", "ada@example.com");
        await page.FillAsync("#contact [name=password]", "hunter2-secret");
        await page.FillAsync("#contact [name=memo]", "memo-secret");
        await page.ClickAsync("#contact button");
    }

    // Submits the form and reports whether anything had cancelled the event by the time it reached
    // the document. The recorder then cancels it itself so a failed navigation cannot replace the page.
    private static Task<bool> Recorded(IPage page, string id) =>
        page.EvaluateAsync<bool>(
            """
            (id) => new Promise((resolve) => {
              document.addEventListener('submit', (e) => { resolve(e.defaultPrevented); e.preventDefault(); }, { once: true });
              document.getElementById(id).requestSubmit();
            })
            """,
            id);

    private Task DispatchSync(Session s) =>
        s.Cdp.SendAsync(
            "ServiceWorker.dispatchSyncEvent",
            new Dictionary<string, object>
            {
                ["origin"] = _site.BaseUrl,
                ["registrationId"] = s.RegistrationId()!,
                ["tag"] = Tag,
                ["lastChance"] = false,
            });

    private static async Task<JsonElement> Items(IPage page) =>
        (await page.EvaluateAsync<JsonElement>(
            """
            () => new Promise((resolve, reject) => {
              const open = indexedDB.open('pwa-forms');
              open.onerror = () => reject(open.error);
              open.onsuccess = () => {
                const db = open.result;
                const all = db.transaction('items').objectStore('items').getAll();
                all.onsuccess = () => { db.close(); resolve(all.result); };
                all.onerror = () => { db.close(); reject(all.error); };
              };
            })
            """)).Clone();

    private static Task PutItem(IPage page, JsonElement item) =>
        page.EvaluateAsync(
            """
            (item) => new Promise((resolve, reject) => {
              const open = indexedDB.open('pwa-forms');
              open.onerror = () => reject(open.error);
              open.onsuccess = () => {
                const db = open.result;
                const tx = db.transaction('items', 'readwrite');
                tx.objectStore('items').put(item);
                tx.oncomplete = () => { db.close(); resolve(); };
                tx.onerror = () => { db.close(); reject(tx.error); };
              };
            })
            """,
            item);

    private async Task<JsonElement> Calls() =>
        JsonDocument.Parse(await Http.GetStringAsync(_site.BaseUrl + "/test-hooks/forms/calls")).RootElement.Clone();

    private async Task<int> CallCount() => (await Calls()).GetArrayLength();

    private async Task SetMode(string value) =>
        (await Http.PostAsync($"{_site.BaseUrl}/test-hooks/forms/mode?value={value}", null)).EnsureSuccessStatusCode();

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);

    private static async Task WaitFor(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await condition()) return;
            }
            catch (Exception ex) when (ex is PlaywrightException or ArgumentOutOfRangeException or InvalidOperationException)
            {
                // The page or the store was not ready yet.
            }

            await Task.Delay(200);
        }

        (await condition()).ShouldBeTrue("the condition was not met in time");
    }
}

/// <summary>
/// The generated scripts with the forms queue on, compared with the same scripts with it off.
/// </summary>
[Collection(FormsSiteCollection.Name)]
public class FormsScriptShapeTests
{
    private const string ClientBlockStart = "  // Forms queue. Only on eligible forms";
    private const string ClientBlockEnd = "else fqInit();\n";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(1) };

    private readonly FormsSiteFixture _site;

    public FormsScriptShapeTests(FormsSiteFixture site) => _site = site;

    [Fact]
    public async Task With_the_queue_off_the_worker_is_the_worker_with_it_on_minus_the_appended_block()
    {
        var on = Normalised(await Get("/sw.js"));
        var off = Normalised(await Get("/forms-off-sw.js"));

        on.ShouldStartWith(off);
        on[off.Length..].ShouldContain("\"pwa-forms\"");
        off.ShouldNotContain("pwa-forms");
        off.ShouldNotContain("forms-sync");
        off.ShouldNotContain("indexedDB");
    }

    [Fact]
    public async Task With_the_queue_off_the_client_is_the_client_with_it_on_minus_the_forms_block()
    {
        var on = await Get("/baryodev-pwa.js");
        var off = await Get("/forms-off-client.js");

        var start = on.IndexOf(ClientBlockStart, StringComparison.Ordinal);
        var end = on.IndexOf(ClientBlockEnd, StringComparison.Ordinal);
        start.ShouldBeGreaterThan(0);
        end.ShouldBeGreaterThan(start);

        on.Remove(start, end + ClientBlockEnd.Length - start).ShouldBe(off);
        off.ShouldNotContain("pwa-forms");
        off.ShouldNotContain("forms-sync");
        off.ShouldNotContain("indexedDB");
    }

    [Fact]
    public async Task With_the_queue_on_the_client_carries_the_form_ids_the_urls_and_the_age()
    {
        var on = await Get("/baryodev-pwa.js");

        on.ShouldContain("var FQ_FORMS = [\"contact\",\"upload\",\"captcha\"];");
        on.ShouldContain("var FQ_MAX_AGE = 259200000;");
        on.ShouldContain("var FQ_TOKEN_URL = BASE + \"/umbraco/pwa/api/forms-sync/token?form=\";");
        on.ShouldContain("var FQ_SUBMIT_URL = BASE + \"/umbraco/pwa/api/forms-sync\";");
    }

    [Fact]
    public async Task Under_a_path_base_the_worker_posts_to_the_prefixed_endpoints()
    {
        var worker = await Get("/path-base-sw.js?b=/app");

        worker.ShouldContain("const FQ_SUBMIT_URL = \"/app/umbraco/pwa/api/forms-sync\";");
        worker.ShouldContain("const FQ_TOKEN_URL = \"/app/umbraco/pwa/api/forms-sync/token?form=\";");
    }

    private static string Normalised(string worker) =>
        System.Text.RegularExpressions.Regex.Replace(worker, "const SHELL_VERSION = \"[0-9a-f]*\";", "const SHELL_VERSION = \"\";");

    private Task<string> Get(string path) => Http.GetStringAsync(_site.BaseUrl + path);
}

/// <summary>
/// The shared site never turns the queue on, so it serves scripts with none of it.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public class FormsOffByDefaultTests
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(1) };

    private readonly LiveSiteFixture _site;

    public FormsOffByDefaultTests(LiveSiteFixture site) => _site = site;

    [Theory]
    [InlineData("/sw.js")]
    [InlineData("/baryodev-pwa.js")]
    public async Task Scripts_served_with_the_option_off_contain_no_forms_queue_code(string path)
    {
        var script = await Http.GetStringAsync(_site.BaseUrl + path);

        script.Length.ShouldBeGreaterThan(1000);
        script.ShouldNotContain("pwa-forms");
        script.ShouldNotContain("forms-sync");
        script.ShouldNotContain("indexedDB");
    }
}
