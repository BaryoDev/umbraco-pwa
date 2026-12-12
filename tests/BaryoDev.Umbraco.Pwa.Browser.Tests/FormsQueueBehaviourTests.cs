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
    private const int EligibleForms = 3;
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
    public async Task Passwords_private_autocomplete_fields_and_the_page_tokens_are_never_stored()
    {
        var s = await Open();

        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);

        var items = await Items(s.Page);
        var raw = items.GetRawText();
        raw.ShouldNotContain("hunter2-secret");
        raw.ShouldNotContain("memo-secret");
        raw.ShouldNotContain("card-secret");
        raw.ShouldNotContain("otp-secret");
        raw.ShouldNotContain("fresh-secret");
        raw.ShouldNotContain("current-secret");
        raw.ShouldNotContain("nested-secret");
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
        await WaitFor("one handler call", async () => await CallCount() == 1);
        await WaitFor("item state sent", async () => await StateIs(s.Page, "sent"));

        var calls = await Calls();
        calls.GetArrayLength().ShouldBe(1);
        calls[0].GetProperty("formId").GetString().ShouldBe("contact");
        calls[0].GetProperty("values").GetProperty("name")[0].GetString().ShouldBe("Ada");
        calls[0].GetProperty("values").TryGetProperty("password", out _).ShouldBeFalse();

        await s.Page.ReloadAsync();
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Sent);
        await WaitFor("empty queue", async () => (await Items(s.Page)).GetArrayLength() == 0);

        await s.Page.ReloadAsync();
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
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
        await WaitFor("item state sent", async () => await StateIs(s.Page, "sent"));
        (await CallCount()).ShouldBe(1);

        await PutItem(s.Page, original);
        await DispatchSync(s);
        await WaitFor("item state sent", async () => await StateIs(s.Page, "sent"));

        var direct = await s.Page.EvaluateAsync<JsonElement>(
            """
            async (json) => {
              const item = JSON.parse(json);
              const r = await fetch('/umbraco/pwa/api/forms-sync', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ token: item.token, values: item.values })
              });
              return { status: r.status, body: await r.json() };
            }
            """,
            original.GetRawText());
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
        await WaitFor("item state failed", async () => await StateIs(s.Page, "failed"));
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
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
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

        await WaitFor("empty queue", async () => (await Items(s.Page)).GetArrayLength() == 0);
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

        await WaitFor("one handler call", async () => await CallCount() == 1);
        // The page replayed it itself, so it says so now, once, and keeps nothing.
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Sent);
        await WaitFor("queue empty", async () => (await Items(s.Page)).GetArrayLength() == 0);
        await s.Page.ReloadAsync();
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        (await s.Page.Locator("#contact + [role=status]").InnerTextAsync()).ShouldNotContain(Sent);
        (await CallCount()).ShouldBe(1);
    }

    [Fact]
    public async Task A_rejected_sync_registration_falls_back_to_the_page_replay()
    {
        var s = await Open(rejectingRegister: true);
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        (await CallCount()).ShouldBe(0);

        await s.Page.Context.SetOfflineAsync(false);

        await WaitFor("one handler call", async () => await CallCount() == 1);
        await WaitFor("queue empty or item sent", async () => (await Items(s.Page)).GetArrayLength() == 0 || await StateIs(s.Page, "sent"));
    }

    [Fact]
    public async Task An_offline_submit_registers_the_pwa_forms_sync_tag()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);

        await WaitFor("the pwa-forms sync tag", async () => (await s.Page.EvaluateAsync<string[]>(
            "async () => await (await navigator.serviceWorker.ready).sync.getTags()")).SequenceEqual(new[] { Tag }));
    }

    [Fact]
    public async Task A_200_reply_that_is_not_the_sites_own_json_leaves_the_item_pending_and_a_later_replay_sends_it()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        await Hook("html-replies", 100);

        await s.Page.Context.SetOfflineAsync(false);
        await DispatchSync(s);
        await WaitFor("item attempted", async () =>
        {
            var i = await Items(s.Page);
            return i.GetArrayLength() > 0 && i[0].GetProperty("attempted").GetBoolean();
        });
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        (await Items(s.Page))[0].GetProperty("state").GetString().ShouldBe("pending");
        (await CallCount()).ShouldBe(0);

        await Hook("html-replies", 0);
        await DispatchSync(s);
        await WaitFor("item state sent", async () => await StateIs(s.Page, "sent"));
        (await CallCount()).ShouldBe(1);
    }

    [Fact]
    public async Task A_duplicate_for_an_item_already_attempted_is_failed_as_unconfirmed_with_its_values_kept()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        var original = (await Items(s.Page))[0].Clone();

        // Set up while still offline. Chromium fires the sync itself when the connection returns, and
        // a replay racing the setup could finish first and mark the item sent.
        await PutItem(s.Page, original, new { attempted = true });
        using (var claim = new HttpRequestMessage(HttpMethod.Post, _site.BaseUrl + "/umbraco/pwa/api/forms-sync")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { token = original.GetProperty("token").GetString(), values = original.GetProperty("values") }),
                System.Text.Encoding.UTF8,
                "application/json"),
        })
        {
            claim.Headers.Add("Origin", _site.BaseUrl);
            (await Http.SendAsync(claim)).EnsureSuccessStatusCode();
        }
        (await CallCount()).ShouldBe(1);

        await s.Page.Context.SetOfflineAsync(false);
        await DispatchSync(s);
        await WaitFor("item state failed", async () => await StateIs(s.Page, "failed"));

        var item = (await Items(s.Page))[0];
        item.GetProperty("reason").GetString().ShouldBe("We could not confirm your message arrived. Check before sending it again.");
        item.GetProperty("values").GetProperty("name")[0].GetString().ShouldBe("Ada");
        (await CallCount()).ShouldBe(1);

        await s.Page.ReloadAsync();
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync("We could not confirm your message arrived");
        (await s.Page.InputValueAsync("#contact [name=name]")).ShouldBe("Ada");
    }

    [Fact]
    public async Task Two_rapid_offline_submits_store_one_item()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await s.Page.FillAsync("#contact [name=name]", "Ada");

        await s.Page.EvaluateAsync("() => { const f = document.getElementById('contact'); f.requestSubmit(); f.requestSubmit(); }");

        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        await WaitFor("enabled submit button", async () => !await s.Page.Locator("#contact button").IsDisabledAsync());
        (await Items(s.Page)).GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task A_prefetched_token_that_expired_is_replaced_once_and_the_item_is_sent()
    {
        // One expired token per prefetch, since the order the page fetches them in is not fixed. Open
        // waits for all of them, so the replacement fetched later gets a real one.
        var s = await Open(prepare: () => Hook("expired-tokens", EligibleForms));
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        (await Items(s.Page))[0].GetProperty("token").GetString().ShouldBe("expired-token");

        await s.Page.Context.SetOfflineAsync(false);
        await DispatchSync(s);

        await WaitFor("item state sent", async () => await StateIs(s.Page, "sent"));
        (await CallCount()).ShouldBe(1);
    }

    [Fact]
    public async Task A_replacement_token_that_is_also_expired_fails_the_item_with_its_values_kept()
    {
        // Every token is expired, so whichever request takes one, the replacement is expired too.
        var s = await Open(prepare: () => Hook("expired-tokens", 99));
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        (await Items(s.Page))[0].GetProperty("token").GetString().ShouldBe("expired-token");

        await s.Page.Context.SetOfflineAsync(false);
        await DispatchSync(s);

        await WaitFor("item state failed", async () => await StateIs(s.Page, "failed"));
        (await Items(s.Page))[0].GetProperty("values").GetProperty("name")[0].GetString().ShouldBe("Ada");
        (await CallCount()).ShouldBe(0);
    }

    [Fact]
    public async Task A_form_with_autocomplete_off_posts_normally_offline_and_is_never_queued()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);

        (await Recorded(s.Page, "private")).ShouldBeFalse();

        (await s.Page.Locator("#private + [role=status]").CountAsync()).ShouldBe(0);
        (await Items(s.Page)).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task A_submit_a_form_handler_already_cancelled_is_not_queued()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await s.Page.FillAsync("#validated [name=name]", "Invalid");
        await s.Page.ClickAsync("#validated button");

        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);

        var items = await Items(s.Page);
        items.GetArrayLength().ShouldBe(1);
        items[0].GetProperty("formId").GetString().ShouldBe("contact");
        (await s.Page.Locator("#validated + [role=status]").InnerTextAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_submit_button_that_was_clicked_is_the_one_stored()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await s.Page.FillAsync("#buttons [name=name]", "Ada");

        await s.Page.ClickAsync("#buttons button[value=draft]");

        await Expect(s.Page.Locator("#buttons + [role=status]")).ToContainTextAsync(Saved);
        var intent = (await Items(s.Page))[0].GetProperty("values").GetProperty("intent");
        intent.GetArrayLength().ShouldBe(1);
        intent[0].GetString().ShouldBe("draft");
    }

    [Fact]
    public async Task Without_Web_Locks_an_item_with_a_live_lease_is_skipped_until_the_lease_is_gone()
    {
        var s = await Open(withoutSyncManager: true, withoutLocks: true);
        (await s.Page.EvaluateAsync<string>("() => typeof navigator.locks")).ShouldBe("undefined");
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        var original = (await Items(s.Page))[0].Clone();
        var live = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
        await PutItem(s.Page, original, new { leaseUntil = live });

        await s.Page.Context.SetOfflineAsync(false);
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        (await CallCount()).ShouldBe(0);
        (await Items(s.Page))[0].GetProperty("state").GetString().ShouldBe("pending");

        await PutItem(s.Page, original, new { leaseUntil = 0 });
        await s.Page.EvaluateAsync("() => window.dispatchEvent(new Event('online'))");

        await WaitFor("one handler call", async () => await CallCount() == 1);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Sent);
    }

    [Fact]
    public async Task A_pending_item_past_the_age_limit_is_failed_and_old_settled_items_are_deleted()
    {
        var s = await Open();
        await s.Page.Context.SetOfflineAsync(true);
        await Submit(s.Page);
        await Expect(s.Page.Locator("#contact + [role=status]")).ToContainTextAsync(Saved);
        var original = (await Items(s.Page))[0].Clone();
        long Ago(int hours) => DateTimeOffset.UtcNow.AddHours(-hours).ToUnixTimeMilliseconds();

        await PutItem(s.Page, original, new { createdAt = Ago(73), token = (string?)null });
        await PutItem(s.Page, original, new { id = "old-failed", state = "failed", createdAt = Ago(100) });
        await PutItem(s.Page, original, new { id = "old-sent", state = "sent", createdAt = Ago(100) });
        await PutItem(s.Page, original, new { id = "recent-failed", state = "failed", createdAt = Ago(80) });

        await s.Page.Context.SetOfflineAsync(false);
        await s.Page.ReloadAsync();

        await WaitFor("two stored items", async () => (await Items(s.Page)).GetArrayLength() == 2);
        var items = (await Items(s.Page)).EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);
        items.Keys.ShouldContain("recent-failed");
        var aged = items[original.GetProperty("id").GetString()!];
        aged.GetProperty("state").GetString().ShouldBe("failed");
        aged.GetProperty("reason").GetString().ShouldBe("This message expired before it could be sent.");
        aged.GetProperty("values").GetProperty("name")[0].GetString().ShouldBe("Ada");
        (await CallCount()).ShouldBe(0);

        // Kept from when it failed, not from when it was written, so the next sweep leaves it for the visitor.
        await s.Page.ReloadAsync();
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        (await Items(s.Page)).EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .ShouldContain(original.GetProperty("id").GetString());
    }

    private async Task Hook(string name, int count) =>
        (await Http.PostAsync($"{_site.BaseUrl}/test-hooks/forms/{name}?count={count}", null)).EnsureSuccessStatusCode();

    private async Task<Session> Open(bool withoutSyncManager = false, bool withoutLocks = false, Func<Task>? prepare = null, bool rejectingRegister = false)
    {
        _site.EnableNetwork();
        await Http.PostAsync(_site.BaseUrl + "/test-hooks/forms/reset", null);
        if (prepare is not null) await prepare();

        var context = await _site.Browser.NewContextAsync(new() { BaseURL = _site.BaseUrl });
        await context.GrantPermissionsAsync(new[] { "background-sync" }, new() { Origin = _site.BaseUrl });
        if (withoutSyncManager) await context.AddInitScriptAsync("delete window.SyncManager;");
        if (rejectingRegister) await context.AddInitScriptAsync("if (window.SyncManager) SyncManager.prototype.register = () => Promise.reject(new Error('Background Sync is disabled.'));");
        if (withoutLocks) await context.AddInitScriptAsync("Object.defineProperty(Navigator.prototype, 'locks', { value: undefined, configurable: true });");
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

        // The page prefetches one token per eligible form: contact, buttons and validated.
        var tokens = Enumerable.Range(0, EligibleForms)
            .Select(_ => page.WaitForResponseAsync(r => r.Url.Contains("/forms-sync/token")))
            .ToArray();
        await page.GotoAsync("/forms-test");
        await Task.WhenAll(tokens);
        await page.EvaluateAsync("async () => { await navigator.serviceWorker.ready; }");
        await WaitFor("the service worker registration", () => Task.FromResult(id is not null));

        return new Session(page, cdp, () => id);
    }

    private static async Task Submit(IPage page, string name = "Ada")
    {
        await page.FillAsync("#contact [name=name]", name);
        await page.FillAsync("#contact [name=email]", "ada@example.com");
        await page.FillAsync("#contact [name=password]", "hunter2-secret");
        await page.FillAsync("#contact [name=memo]", "memo-secret");
        await page.FillAsync("#contact [name=card]", "4111-card-secret");
        await page.FillAsync("#contact [name=code]", "otp-secret");
        await page.FillAsync("#contact [name=fresh]", "fresh-secret");
        await page.FillAsync("#contact [name=current]", "current-secret");
        await page.FillAsync("#contact [name=nested]", "nested-secret");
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

    // Returned as a JSON string: Playwright's own object serialisation adds "$id" members.
    private static async Task<JsonElement> Items(IPage page) =>
        JsonDocument.Parse(await page.EvaluateAsync<string>(
            """
            () => new Promise((resolve, reject) => {
              const open = indexedDB.open('pwa-forms');
              open.onerror = () => reject(open.error);
              open.onsuccess = () => {
                const db = open.result;
                const all = db.transaction('items').objectStore('items').getAll();
                all.onsuccess = () => { db.close(); resolve(JSON.stringify(all.result)); };
                all.onerror = () => { db.close(); reject(all.error); };
              };
            })
            """)).RootElement.Clone();

    private static async Task<bool> StateIs(IPage page, string state)
    {
        var items = await Items(page);
        return items.GetArrayLength() > 0 && items[0].GetProperty("state").GetString() == state;
    }

    // Writes the item with some of its fields replaced, to set up a state the page would not reach quickly.
    private static Task PutItem(IPage page, JsonElement item, object? patch = null) =>
        page.EvaluateAsync(
            """
            (arg) => new Promise((resolve, reject) => {
              const item = { ...JSON.parse(arg.item), ...JSON.parse(arg.patch) };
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
            new { item = item.GetRawText(), patch = JsonSerializer.Serialize(patch ?? new { }) });

    private async Task<JsonElement> Calls() =>
        JsonDocument.Parse(await Http.GetStringAsync(_site.BaseUrl + "/test-hooks/forms/calls")).RootElement.Clone();

    private async Task<int> CallCount() => (await Calls()).GetArrayLength();

    private async Task SetMode(string value) =>
        (await Http.PostAsync($"{_site.BaseUrl}/test-hooks/forms/mode?value={value}", null)).EnsureSuccessStatusCode();

    private static ILocatorAssertions Expect(ILocator locator) => Assertions.Expect(locator);

    private static async Task WaitFor(string what, Func<Task<bool>> condition)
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

        (await condition()).ShouldBeTrue($"timed out waiting for: {what}");
    }
}

/// <summary>
/// The generated scripts with the forms queue on, compared with the same scripts with it off.
/// </summary>
[Collection(FormsSiteCollection.Name)]
public class FormsScriptShapeTests
{
    private const string OffLine = "  if (\"indexedDB\" in window) try { indexedDB.deleteDatabase(\"pwa-forms\") } catch (e) {}\n";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(1) };

    private readonly FormsSiteFixture _site;

    public FormsScriptShapeTests(FormsSiteFixture site) => _site = site;

    [Fact]
    public async Task With_the_queue_off_the_worker_carries_no_forms_code_at_all()
    {
        var on = await Get("/sw.js");
        var off = await Get("/forms-off-sw.js");

        on.ShouldContain("\"pwa-forms\"");
        off.ShouldNotContain("pwa-forms");
        off.ShouldNotContain("forms-sync");
        off.ShouldNotContain("indexedDB");
        off.ShouldNotContain("fqSweep");
    }

    [Fact]
    public async Task With_the_queue_off_the_client_has_only_the_database_delete_line_beyond_the_original_script()
    {
        var on = await Get("/baryodev-pwa.js");
        var off = await Get("/forms-off-client.js");

        // Main's client has the content sync block, then a newline, then the registration. The delete
        // line is the only thing that sits between them here.
        var spliced = "  }\n" + OffLine + "  if (\"serviceWorker\" in navigator) {";
        off.ShouldContain(spliced);
        off.Split(OffLine).Length.ShouldBe(2);

        var rest = off.Replace(OffLine, string.Empty);
        rest.ShouldContain("  }\n  if (\"serviceWorker\" in navigator) {");
        rest.ShouldNotContain("pwa-forms");
        rest.ShouldNotContain("forms-sync");
        rest.ShouldNotContain("indexedDB");
        rest.ShouldNotContain("fqInit");

        on.ShouldNotContain(OffLine);
        on.ShouldContain("var FQ_TAG = \"pwa-forms\";");
    }

    [Fact]
    public async Task With_the_queue_on_the_client_carries_the_form_ids_the_urls_and_the_age()
    {
        var on = await Get("/baryodev-pwa.js");

        on.ShouldContain("var FQ_FORMS = [\"contact\",\"upload\",\"captcha\",\"buttons\",\"private\",\"validated\"];");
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
    public async Task Scripts_served_with_the_option_off_contain_no_forms_queue_code_beyond_the_database_delete(string path)
    {
        const string offLine = "  if (\"indexedDB\" in window) try { indexedDB.deleteDatabase(\"pwa-forms\") } catch (e) {}\n";
        var served = await Http.GetStringAsync(_site.BaseUrl + path);

        served.Length.ShouldBeGreaterThan(1000);
        (served.Split(offLine).Length - 1).ShouldBe(path == "/baryodev-pwa.js" ? 1 : 0);
        var script = served.Replace(offLine, string.Empty);
        script.ShouldNotContain("pwa-forms");
        script.ShouldNotContain("forms-sync");
        script.ShouldNotContain("indexedDB");
    }
}
