using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// Executes the manifest editor inside the shipped dashboard, with the settings API stubbed so each
/// status the real controller can return is reachable.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public class ManifestEditorTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private const string Page = """
        <!doctype html><html><head>
        <script type="importmap">{"imports":{
          "@umbraco-cms/backoffice/context-api":"data:text/javascript,export class UmbContextConsumer{asPromise(){return new Promise(r=>this._r=r)}request(){this._r?.({getLatestToken:async()=>'stub-token'})}}",
          "@umbraco-cms/backoffice/auth":"data:text/javascript,export const UMB_AUTH_CONTEXT='auth'",
          "@umbraco-cms/backoffice/element-api":"data:text/javascript,export const UmbElementMixin=B=>class extends B{provideContext(){return{destroy(){}}}}"
        }}</script>
        <script type="module" src="/App_Plugins/BaryoDev.Pwa/dashboard.js"></script>
        </head><body><baryodev-pwa-dashboard></baryodev-pwa-dashboard></body></html>
        """;

    private readonly LiveSiteFixture _site;

    public ManifestEditorTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task The_fields_load_with_the_stored_values_and_the_appsettings_placeholders()
    {
        var api = new SettingsApi();
        api.Stored["name"] = "Stored name";
        var page = await Open(api);

        (await ValueOf(page, "name")).ShouldBe("Stored name");
        (await ValueOf(page, "shortName")).ShouldBe("");
        (await page.Locator("#pwa-m-shortName").GetAttributeAsync("placeholder")).ShouldBe("Config short");
        (await page.Locator("#pwa-m-startUrl").GetAttributeAsync("placeholder")).ShouldBe("/config-start");
        (await page.Locator("[data-field=name] .pwa-m-tag").InnerTextAsync()).ShouldBe("edited");
        (await page.Locator("[data-field=shortName] .pwa-m-tag").InnerTextAsync()).ShouldBe("from appsettings");
        (await page.Locator("label[for=pwa-m-name]").CountAsync()).ShouldBe(1);
        (await page.Locator("label[for=pwa-m-orientation]").CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Save_sends_the_token_the_revision_and_exactly_the_fields_as_typed_with_blank_as_null()
    {
        var api = new SettingsApi { Revision = 7 };
        var page = await Open(api);

        await Type(page, "name", "Typed name");
        await Type(page, "shortName", "   ");
        await Type(page, "display", "fullscreen");
        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 1);

        var put = api.Calls.Single(c => c.Method == "PUT");
        put.Auth.ShouldBe("Bearer stub-token");
        using var body = JsonDocument.Parse(put.Body!);
        body.RootElement.GetProperty("revision").GetInt64().ShouldBe(7);
        var manifest = body.RootElement.GetProperty("manifest");
        manifest.GetProperty("name").GetString().ShouldBe("Typed name");
        manifest.GetProperty("display").GetString().ShouldBe("fullscreen");
        foreach (var key in new[] { "shortName", "startUrl", "description", "orientation", "themeColor", "backgroundColor" })
        {
            manifest.GetProperty(key).ValueKind.ShouldBe(JsonValueKind.Null, key);
        }
    }

    [Fact]
    public async Task A_400_shows_the_message_beside_its_field_keeps_what_was_typed_and_leaves_the_form_usable()
    {
        var api = new SettingsApi();
        api.Put = _ => (400, new { errors = new[] { new { field = "startUrl", message = "Start URL must stay on this site." } } });
        var page = await Open(api);

        await Type(page, "name", "Typed name");
        await Type(page, "startUrl", "https://elsewhere.example/");
        await page.Locator("#pwa-m-save").ClickAsync();

        var error = page.Locator("[data-field=startUrl] .pwa-m-error");
        await error.WaitForAsync();
        (await error.InnerTextAsync()).ShouldBe("Start URL must stay on this site.");
        (await page.Locator("[data-field=name] .pwa-m-error").CountAsync()).ShouldBe(0);
        (await page.Locator("[role=alert]").CountAsync()).ShouldBe(1);
        (await ValueOf(page, "name")).ShouldBe("Typed name");
        (await ValueOf(page, "startUrl")).ShouldBe("https://elsewhere.example/");
        (await page.Locator("#pwa-m-save").GetAttributeAsync("disabled")).ShouldBeNull();

        api.Put = null;
        await Type(page, "startUrl", "/fixed");
        await page.Locator("#pwa-m-save").ClickAsync();
        await page.Locator("[role=status]").Filter(new() { HasTextString = "Saved." }).WaitForAsync();
        api.Calls.Count(c => c.Method == "PUT").ShouldBe(2);
        (await page.Locator("[role=alert]").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_409_says_someone_else_saved_first_and_shows_the_stored_values_again()
    {
        var api = new SettingsApi { Revision = 3 };
        api.Put = _ =>
        {
            api.Revision = 9;
            api.Stored["name"] = "Their name";
            return (409, new { revision = 9 });
        };
        var page = await Open(api);

        await Type(page, "name", "My name");
        await page.Locator("#pwa-m-save").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldContain("Someone else saved first");
        (await ValueOf(page, "name")).ShouldBe("Their name");
        api.Calls.Count(c => c.Method == "GET").ShouldBe(2);

        api.Put = null;
        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 2);
        using var body = JsonDocument.Parse(api.Calls.Last(c => c.Method == "PUT").Body!);
        body.RootElement.GetProperty("revision").GetInt64().ShouldBe(9);
    }

    [Fact]
    public async Task Reset_asks_first_and_sends_DELETE_only_once_confirmed()
    {
        var api = new SettingsApi();
        api.Stored["name"] = "Stored name";
        var page = await Open(api);

        await page.Locator("#pwa-m-reset").ClickAsync();
        await page.Locator("#pwa-m-reset-yes").WaitForAsync();
        api.Calls.Count(c => c.Method == "DELETE").ShouldBe(0);

        await page.Locator("#pwa-m-reset-no").ClickAsync();
        await page.Locator("#pwa-m-reset").WaitForAsync();
        api.Calls.Count(c => c.Method == "DELETE").ShouldBe(0);

        await page.Locator("#pwa-m-reset").ClickAsync();
        await page.Locator("#pwa-m-reset-yes").ClickAsync();
        await page.Locator("[role=status]").Filter(new() { HasTextString = "Reset." }).WaitForAsync();

        api.Calls.Count(c => c.Method == "DELETE").ShouldBe(1);
        api.Calls.Single(c => c.Method == "DELETE").Auth.ShouldBe("Bearer stub-token");
        (await ValueOf(page, "name")).ShouldBe("");
    }

    [Fact]
    public async Task Warnings_from_a_successful_save_are_listed_and_do_not_block()
    {
        var api = new SettingsApi();
        api.Put = _ => (200, new { revision = 4, warnings = new[] { "No 512 pixel icon.", "Theme colour is close to white." } });
        var page = await Open(api);

        await Type(page, "name", "Typed name");
        await page.Locator("#pwa-m-save").ClickAsync();

        var items = page.Locator(".pwa-m-warnings li");
        await items.First.WaitForAsync();
        (await items.CountAsync()).ShouldBe(2);
        (await items.Nth(1).InnerTextAsync()).ShouldBe("Theme colour is close to white.");
        (await page.Locator("[role=alert]").CountAsync()).ShouldBe(0);
        (await page.Locator("#pwa-m-save").GetAttributeAsync("disabled")).ShouldBeNull();
    }

    [Fact]
    public async Task Server_messages_containing_markup_are_shown_as_text()
    {
        var api = new SettingsApi();
        api.Put = _ => (400, new
        {
            errors = new[]
            {
                new { field = "name", message = "<img src=x onerror=window.__xss=1>" },
                new { field = "elsewhere", message = "<b onclick=window.__xss=2>bold</b>" },
            },
        });
        var page = await Open(api);

        await page.Locator("#pwa-m-save").ClickAsync();
        await page.Locator("[data-field=name] .pwa-m-error").WaitForAsync();

        (await page.Locator("[data-field=name] .pwa-m-error").InnerTextAsync())
            .ShouldBe("<img src=x onerror=window.__xss=1>");
        (await page.Locator("[role=alert]").InnerTextAsync()).ShouldContain("<b onclick=window.__xss=2>bold</b>");
        (await page.Locator("baryodev-pwa-manifest img, baryodev-pwa-manifest b").CountAsync()).ShouldBe(0);
        (await page.EvaluateAsync<bool>("() => window.__xss === undefined")).ShouldBeTrue();

        api.Put = _ => (200, new { revision = 4, warnings = new[] { "<svg onload=window.__xss=3>" } });
        await page.Locator("#pwa-m-save").ClickAsync();
        var warning = page.Locator(".pwa-m-warnings li");
        await warning.WaitForAsync();
        (await warning.InnerTextAsync()).ShouldBe("<svg onload=window.__xss=3>");
        (await page.Locator("baryodev-pwa-manifest svg").CountAsync()).ShouldBe(0);
        (await page.EvaluateAsync<bool>("() => window.__xss === undefined")).ShouldBeTrue();
    }

    [Fact]
    public async Task Use_appsettings_clears_only_that_field()
    {
        var api = new SettingsApi();
        api.Stored["name"] = "Stored name";
        api.Stored["shortName"] = "Stored short";
        var page = await Open(api);

        await page.Locator("[data-field=name] .pwa-m-use").ClickAsync();

        (await ValueOf(page, "name")).ShouldBe("");
        (await ValueOf(page, "shortName")).ShouldBe("Stored short");
        (await page.Locator("[data-field=name] .pwa-m-tag").InnerTextAsync()).ShouldBe("from appsettings");
        (await page.Locator("[data-field=shortName] .pwa-m-tag").InnerTextAsync()).ShouldBe("edited");
    }

    [Fact]
    public async Task Buttons_are_disabled_while_a_request_is_in_flight()
    {
        var gate = new TaskCompletionSource();
        var api = new SettingsApi { PutGate = gate.Task };
        var page = await Open(api);

        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 1);

        (await page.Locator("#pwa-m-save").GetAttributeAsync("disabled")).ShouldNotBeNull();
        (await page.Locator("#pwa-m-reset").GetAttributeAsync("disabled")).ShouldNotBeNull();

        gate.SetResult();
        await page.Locator("[role=status]").Filter(new() { HasTextString = "Saved." }).WaitForAsync();
        (await page.Locator("#pwa-m-save").GetAttributeAsync("disabled")).ShouldBeNull();
    }

    [Fact]
    public async Task A_failed_save_shows_a_message_and_loses_nothing_typed()
    {
        var api = new SettingsApi();
        api.Put = _ => (500, new { });
        var page = await Open(api);

        await Type(page, "description", "Typed description");
        await page.Locator("#pwa-m-save").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldContain("500");
        (await ValueOf(page, "description")).ShouldBe("Typed description");
        (await page.Locator("#pwa-m-save").GetAttributeAsync("disabled")).ShouldBeNull();
    }

    [Fact]
    public async Task Typing_marks_the_field_edited_and_shows_use_appsettings_for_that_field_only()
    {
        var api = new SettingsApi();
        var page = await Open(api);

        (await page.Locator("[data-field=shortName] .pwa-m-use").IsVisibleAsync()).ShouldBeFalse();
        await Type(page, "shortName", "Typed short");

        (await page.Locator("[data-field=shortName] .pwa-m-tag").InnerTextAsync()).ShouldBe("edited");
        (await page.Locator("[data-field=shortName] .pwa-m-use").IsVisibleAsync()).ShouldBeTrue();
        (await page.Locator("[data-field=name] .pwa-m-tag").InnerTextAsync()).ShouldBe("from appsettings");
        (await page.Locator("[data-field=name] .pwa-m-use").IsVisibleAsync()).ShouldBeFalse();

        await Type(page, "shortName", "   ");
        (await page.Locator("[data-field=shortName] .pwa-m-tag").InnerTextAsync()).ShouldBe("from appsettings");
        (await page.Locator("[data-field=shortName] .pwa-m-use").IsVisibleAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task The_swatch_follows_a_valid_colour_and_ignores_a_hostile_value()
    {
        var api = new SettingsApi();
        var page = await Open(api);

        (await SwatchOf(page, "themeColor")).ShouldBe("rgb(17, 34, 51)");

        await Type(page, "themeColor", "#ff0000");
        (await SwatchOf(page, "themeColor")).ShouldBe("rgb(255, 0, 0)");

        await Type(page, "themeColor", "red;x");
        (await SwatchOf(page, "themeColor")).ShouldBe("rgba(0, 0, 0, 0)");
        (await page.Locator("[data-field=themeColor] .pwa-m-swatch").GetAttributeAsync("style"))
            .ShouldNotContain("x");
    }

    [Fact]
    public async Task The_display_select_offers_appsettings_and_every_display_mode()
    {
        var api = new SettingsApi();
        var page = await Open(api);

        var values = await page.EvalOnSelectorAsync<string[]>("#pwa-m-display", "e => e.options.map(o => o.value)");
        values.ShouldBe(new[] { "", "standalone", "minimal-ui", "fullscreen", "browser" });
        var first = await page.EvalOnSelectorAsync<string>("#pwa-m-display", "e => e.options[0].name");
        first.ShouldBe("Use appsettings");
    }

    [Fact]
    public async Task An_appsettings_name_with_a_double_quote_appears_intact_as_the_placeholder()
    {
        var api = new SettingsApi();
        api.Config["name"] = "a\"b'c<d";
        var page = await Open(api);

        (await page.Locator("#pwa-m-name").GetAttributeAsync("placeholder")).ShouldBe("a\"b'c<d");
        (await page.Locator("#pwa-m-shortName").GetAttributeAsync("placeholder")).ShouldBe("Config short");
    }

    [Fact]
    public async Task A_400_that_is_a_framework_problem_shows_its_detail()
    {
        var api = new SettingsApi();
        api.Put = _ => (400, new { title = "Bad Request", detail = "The request body is not valid JSON." });
        var page = await Open(api);

        await page.Locator("#pwa-m-save").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldBe("The request body is not valid JSON.");
        (await page.Locator(".pwa-m-error").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_400_with_an_errors_object_or_empty_messages_says_not_saved_with_the_status()
    {
        var api = new SettingsApi();
        api.Put = _ => (400, new { errors = new { name = new[] { "Too long." } } });
        var page = await Open(api);

        await page.Locator("#pwa-m-save").ClickAsync();
        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldBe("Not saved (400)");

        api.Put = _ => (400, new { errors = new[] { new { field = "name", message = "" } } });
        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 2);
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldBe("Not saved (400)");
        (await alert.InnerTextAsync()).ShouldNotContain("correcting");
        (await page.Locator(".pwa-m-error").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_503_shows_its_detail()
    {
        var api = new SettingsApi();
        api.Put = _ => (503, new { title = "Unavailable", detail = "Settings cannot be saved right now." });
        var page = await Open(api);

        await page.Locator("#pwa-m-save").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldBe("Settings cannot be saved right now.");
    }

    [Fact]
    public async Task A_401_on_save_says_access_is_missing_and_loses_nothing_typed()
    {
        var api = new SettingsApi();
        api.Put = _ => (401, new { });
        var page = await Open(api);

        await Type(page, "description", "Typed description");
        await page.Locator("#pwa-m-save").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldContain("do not have access");
        (await ValueOf(page, "description")).ShouldBe("Typed description");
        (await page.Locator("#pwa-m-save").GetAttributeAsync("disabled")).ShouldBeNull();
    }

    [Fact]
    public async Task A_network_failure_on_save_shows_a_message_and_loses_nothing_typed()
    {
        var api = new SettingsApi { AbortPut = true };
        var page = await Open(api);

        await Type(page, "description", "Typed description");
        await page.Locator("#pwa-m-save").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldContain("Could not reach the server");
        (await ValueOf(page, "description")).ShouldBe("Typed description");
        (await page.Locator("#pwa-m-save").GetAttributeAsync("disabled")).ShouldBeNull();
    }

    [Fact]
    public async Task A_failed_reset_shows_a_message_and_keeps_the_stored_values()
    {
        var api = new SettingsApi();
        api.Stored["name"] = "Stored name";
        api.Delete = () => (500, new { });
        var page = await Open(api);

        await page.Locator("#pwa-m-reset").ClickAsync();
        await page.Locator("#pwa-m-reset-yes").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldContain("reset (500)");
        (await ValueOf(page, "name")).ShouldBe("Stored name");
        (await page.Locator("[role=status]").InnerTextAsync()).ShouldBe("");
    }

    [Fact]
    public async Task A_failed_reload_after_a_409_says_the_form_could_not_be_refreshed()
    {
        var api = new SettingsApi();
        api.Put = _ =>
        {
            api.Get = () => (500, new { });
            return (409, new { revision = 9 });
        };
        var page = await Open(api);

        await Type(page, "name", "My name");
        await page.Locator("#pwa-m-save").ClickAsync();

        var alert = page.Locator("[role=alert]");
        await alert.WaitForAsync();
        (await alert.InnerTextAsync()).ShouldContain("Someone else saved first, but the form could not be refreshed");
        (await alert.InnerTextAsync()).ShouldNotContain("nothing was saved");
    }

    [Fact]
    public async Task Cancel_on_the_reset_confirmation_sends_nothing()
    {
        var api = new SettingsApi();
        api.Stored["name"] = "Stored name";
        var page = await Open(api);

        await page.Locator("#pwa-m-reset").ClickAsync();
        await page.Locator("#pwa-m-reset-no").ClickAsync();
        await page.Locator("#pwa-m-reset").WaitForAsync();

        api.Calls.Count(c => c.Method != "GET").ShouldBe(0);
        (await ValueOf(page, "name")).ShouldBe("Stored name");
    }

    [Fact]
    public async Task A_200_on_load_that_is_not_an_object_is_a_load_error_not_an_empty_form()
    {
        var api = new SettingsApi { Get = () => (200, "not an object") };
        var page = await Open(api, "#pwa-m-retry");

        (await page.Locator("#pwa-m-save").CountAsync()).ShouldBe(0);
        (await page.Locator("baryodev-pwa-manifest .pwa-m-error").InnerTextAsync()).ShouldContain("could not be read");
    }

    [Fact]
    public async Task Inputs_are_disabled_while_a_save_is_in_flight_and_enabled_again_after()
    {
        var gate = new TaskCompletionSource();
        var api = new SettingsApi { PutGate = gate.Task };
        var page = await Open(api);

        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 1);
        await page.Locator("#pwa-m-save[disabled]").WaitForAsync(new() { State = WaitForSelectorState.Attached });

        foreach (var key in new[] { "name", "description", "display", "themeColor" })
        {
            (await page.EvalOnSelectorAsync<bool>($"#pwa-m-{key}", "e => e.disabled")).ShouldBeTrue(key);
        }

        gate.SetResult();
        await page.Locator("[role=status]").Filter(new() { HasTextString = "Saved." }).WaitForAsync();
        (await page.EvalOnSelectorAsync<bool>("#pwa-m-name", "e => e.disabled")).ShouldBeFalse();
    }

    [Fact]
    public async Task The_status_node_persists_and_focus_returns_to_save_after_success_or_to_the_alert_after_failure()
    {
        var api = new SettingsApi();
        var page = await Open(api);
        // The preview's uui-button is an undefined element and cannot take focus, so the call is recorded.
        await page.EvaluateAsync(@"() => {
            window.__status = document.querySelector('[role=status]');
            window.__focused = [];
            const focus = HTMLElement.prototype.focus;
            HTMLElement.prototype.focus = function () { window.__focused.push(this.id || this.className); return focus.call(this); };
        }");

        await page.Locator("#pwa-m-save").ClickAsync();
        await page.Locator("[role=status]").Filter(new() { HasTextString = "Saved." }).WaitForAsync();

        (await page.EvaluateAsync<bool>("() => window.__status === document.querySelector('[role=status]') && window.__status.isConnected"))
            .ShouldBeTrue();
        (await page.EvaluateAsync<string>("() => window.__focused.at(-1)")).ShouldBe("pwa-m-save");

        api.Put = _ => (500, new { });
        await page.Locator("#pwa-m-save").ClickAsync();
        await page.Locator("[role=alert]").WaitForAsync();
        (await page.EvaluateAsync<string>("() => window.__focused.at(-1)")).ShouldContain("pwa-m-alert");
    }

    [Fact]
    public async Task A_refused_field_carries_its_error_on_the_host_when_no_inner_control_is_reachable()
    {
        var api = new SettingsApi();
        api.Put = _ => (400, new { errors = new[] { new { field = "startUrl", message = "Start URL must stay on this site." } } });
        var page = await Open(api);

        await page.Locator("#pwa-m-save").ClickAsync();
        await page.Locator("[data-field=startUrl] .pwa-m-error").WaitForAsync();

        var field = page.Locator("#pwa-m-startUrl");
        await Assertions.Expect(field).ToHaveAttributeAsync("aria-invalid", "true");
        await Assertions.Expect(field).ToHaveAttributeAsync("aria-describedby", "pwa-m-startUrl-error");
    }

    private const string PickedPage = "11111111-2222-4333-8444-555555555555";

    [Fact]
    public async Task The_offline_page_row_shows_the_stored_page_by_name_and_url()
    {
        var api = new SettingsApi { OfflineKey = PickedPage };
        var page = await Open(api);

        (await ValueOf(page, "offlinePage")).ShouldBe(PickedPage);
        var info = await page.Locator("[data-offline] .pwa-m-offline-info").InnerTextAsync();
        info.ShouldContain("Offline page");
        info.ShouldContain("/offline/");
        (await page.Locator("[data-offline] .pwa-m-offline-clear").IsVisibleAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task With_no_offline_page_stored_the_row_says_the_default_is_used_and_has_nothing_to_clear()
    {
        var page = await Open(new SettingsApi());

        (await page.Locator("[data-offline] .pwa-m-offline-info").InnerTextAsync()).ShouldContain("default offline page");
        (await ValueOf(page, "offlinePage")).ShouldBe("");
        (await page.Locator("[data-offline] .pwa-m-offline-clear").IsVisibleAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_save_that_leaves_the_offline_page_alone_does_not_send_it_and_a_changed_one_does()
    {
        var api = new SettingsApi();
        var page = await Open(api);

        await Type(page, "name", "Typed name");
        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 1);
        using (var first = JsonDocument.Parse(api.Calls.Single(c => c.Method == "PUT").Body!))
        {
            first.RootElement.TryGetProperty("offlinePage", out _).ShouldBeFalse();
        }

        await page.Locator("[role=status]").Filter(new() { HasTextString = "Saved." }).WaitForAsync();
        await Type(page, "offlinePage", PickedPage);
        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 2);
        using var second = JsonDocument.Parse(api.Calls.Last(c => c.Method == "PUT").Body!);
        second.RootElement.GetProperty("offlinePage").GetProperty("documentKey").GetString().ShouldBe(PickedPage);

        await page.Locator("[data-offline] .pwa-m-offline-info").Filter(new() { HasTextString = "/offline/" }).WaitForAsync();
    }

    [Fact]
    public async Task The_use_the_default_control_clears_the_field_and_the_next_save_sends_a_null_key()
    {
        var api = new SettingsApi { OfflineKey = PickedPage };
        var page = await Open(api);

        await page.Locator("[data-offline] .pwa-m-offline-clear").ClickAsync();

        (await ValueOf(page, "offlinePage")).ShouldBe("");
        (await page.Locator("[data-offline] .pwa-m-offline-clear").IsVisibleAsync()).ShouldBeFalse();
        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 1);
        using var body = JsonDocument.Parse(api.Calls.Single(c => c.Method == "PUT").Body!);
        body.RootElement.GetProperty("offlinePage").GetProperty("documentKey").ValueKind.ShouldBe(JsonValueKind.Null);
        await page.Locator("[data-offline] .pwa-m-offline-info").Filter(new() { HasTextString = "default offline page" }).WaitForAsync();
    }

    [Fact]
    public async Task A_400_on_the_offline_page_shows_beside_that_row_and_no_other_field()
    {
        var api = new SettingsApi();
        api.Put = _ => (400, new { errors = new[] { new { field = "offlinePage", message = "That page is protected." } } });
        var page = await Open(api);

        await Type(page, "offlinePage", PickedPage);
        await page.Locator("#pwa-m-save").ClickAsync();

        var error = page.Locator("[data-offline] .pwa-m-error");
        await error.WaitForAsync();
        (await error.InnerTextAsync()).ShouldBe("That page is protected.");
        (await page.Locator("[data-field] .pwa-m-error").CountAsync()).ShouldBe(0);
        (await ValueOf(page, "offlinePage")).ShouldBe(PickedPage);
        await Assertions.Expect(page.Locator("#pwa-m-offlinePage")).ToHaveAttributeAsync("aria-describedby", "pwa-m-offlinePage-error");
    }

    [Fact]
    public async Task A_key_that_is_not_a_guid_is_refused_beside_the_row_without_a_request()
    {
        var api = new SettingsApi();
        var page = await Open(api);

        await Type(page, "offlinePage", "not a key");
        await page.Locator("#pwa-m-save").ClickAsync();

        await page.Locator("[data-offline] .pwa-m-error").WaitForAsync();
        api.Calls.Count(c => c.Method == "PUT").ShouldBe(0);
    }

    [Fact]
    public async Task The_backoffice_document_picker_is_used_when_it_is_defined()
    {
        var api = new SettingsApi { OfflineKey = PickedPage };
        var page = await Open(api, initScript: "customElements.define('umb-input-document', class extends HTMLElement {})");

        (await page.Locator("[data-offline] umb-input-document").CountAsync()).ShouldBe(1);
        (await page.Locator("[data-offline] uui-input").CountAsync()).ShouldBe(0);
        (await ValueOf(page, "offlinePage")).ShouldBe(PickedPage);

        var group = page.Locator("[data-offline] .pwa-m-control");
        await Assertions.Expect(group).ToHaveAttributeAsync("role", "group");
        await Assertions.Expect(group).ToHaveAttributeAsync("aria-labelledby", "pwa-m-offlinePage-label");
        await Assertions.Expect(page.Locator("#pwa-m-offlinePage-label")).ToHaveTextAsync("Offline page");

        await Type(page, "offlinePage", "");
        await page.Locator("#pwa-m-save").ClickAsync();
        await api.WaitForCalls("PUT", 1);
        using var body = JsonDocument.Parse(api.Calls.Single(c => c.Method == "PUT").Body!);
        body.RootElement.GetProperty("offlinePage").GetProperty("documentKey").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    // The preview has no real uui-* elements, so a field is a plain element whose value is a property.
    // The events are dispatched so the editor's own listeners run, as they do for a person typing.
    private static Task Type(IPage page, string key, string value) =>
        page.EvaluateAsync(
            @"([k, v]) => {
                const el = document.querySelector('#pwa-m-' + k);
                el.value = v;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
            }",
            new[] { key, value });

    private static Task<string> ValueOf(IPage page, string key) =>
        page.EvalOnSelectorAsync<string>($"#pwa-m-{key}", "e => e.value");

    private static Task<string> SwatchOf(IPage page, string key) =>
        page.EvalOnSelectorAsync<string>(
            $"[data-field={key}] .pwa-m-swatch", "e => getComputedStyle(e).backgroundColor");

    private async Task<IPage> Open(SettingsApi api, string ready = "#pwa-m-save", string? initScript = null)
    {
        var page = await _site.NewPageAsync();
        if (initScript is not null) await page.AddInitScriptAsync(initScript);
        await page.RouteAsync("**/manifest-editor-test.html", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = Page,
        }));
        await page.RouteAsync("**/umbraco/management/api/v1/baryodev/pwa/**", route => api.Handle(route));
        await page.GotoAsync("/manifest-editor-test.html");
        await page.Locator(ready).WaitForAsync(new() { State = WaitForSelectorState.Attached });
        return page;
    }

    private sealed class SettingsApi
    {
        private readonly object _gate = new();

        public long Revision { get; set; } = 3;
        public string? OfflineKey { get; set; }
        public Dictionary<string, string?> Stored { get; } = new();
        public Func<IRequest, (int Status, object Body)>? Put { get; set; }
        public Task? PutGate { get; init; }
        public bool AbortPut { get; init; }
        public Func<(int Status, object Body)>? Get { get; set; }
        public Func<(int Status, object Body)>? Delete { get; set; }

        public Dictionary<string, string?> Config { get; } = new()
        {
            ["name"] = "Config name",
            ["shortName"] = "Config short",
            ["startUrl"] = "/config-start",
            ["themeColor"] = "#112233",
        };

        public List<(string Method, string? Auth, string? Body)> Calls { get; } = new();

        public async Task Handle(IRoute route)
        {
            var request = route.Request;
            if (!request.Url.EndsWith("/settings", StringComparison.Ordinal))
            {
                await Fulfill(route, 200, new { items = Array.Empty<object>(), total = 0, skip = 0, take = 0, checks = Array.Empty<object>() });
                return;
            }

            lock (_gate)
            {
                Calls.Add((request.Method, request.Headers.GetValueOrDefault("authorization"), request.PostData));
            }

            if (request.Method == "GET")
            {
                if (Get is not null)
                {
                    var (getStatus, getBody) = Get();
                    await Fulfill(route, getStatus, getBody);
                    return;
                }

                object view;
                lock (_gate)
                {
                    view = new
                    {
                        revision = Revision,
                        stored = Stored.Count == 0 ? null : new Dictionary<string, string?>(Stored),
                        config = Config,
                        effective = Config,
                        offlinePage = new
                        {
                            documentKey = OfflineKey,
                            name = OfflineKey is null ? null : "Offline page",
                            url = OfflineKey is null ? null : "/offline/",
                            resolved = OfflineKey is not null,
                        },
                    };
                }

                await Fulfill(route, 200, view);
            }
            else if (request.Method == "PUT")
            {
                if (PutGate is not null) await PutGate;
                if (AbortPut)
                {
                    await route.AbortAsync();
                    return;
                }

                if (Put is not null)
                {
                    var (status, body) = Put(request);
                    await Fulfill(route, status, body);
                    return;
                }

                using var doc = JsonDocument.Parse(request.PostData!);
                lock (_gate)
                {
                    Stored.Clear();
                    foreach (var p in doc.RootElement.GetProperty("manifest").EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.String) Stored[p.Name] = p.Value.GetString();
                    }

                    if (doc.RootElement.TryGetProperty("offlinePage", out var offline))
                    {
                        OfflineKey = offline.GetProperty("documentKey").GetString();
                    }

                    Revision++;
                }

                await Fulfill(route, 200, new { revision = Revision, warnings = Array.Empty<string>() });
            }
            else
            {
                if (Delete is not null)
                {
                    var (status, body) = Delete();
                    await Fulfill(route, status, body);
                    return;
                }

                lock (_gate)
                {
                    Stored.Clear();
                    Revision++;
                }

                await Fulfill(route, 200, new { revision = Revision });
            }
        }

        public async Task WaitForCalls(string method, int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (_gate)
                {
                    if (Calls.Count(c => c.Method == method) >= count) return;
                }

                await Task.Delay(25);
            }

            throw new TimeoutException($"No {method} number {count} arrived.");
        }

        private static Task Fulfill(IRoute route, int status, object body) => route.FulfillAsync(new()
        {
            Status = status,
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(body, JsonOptions),
        });
    }
}
