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

    // The preview has no real uui-* elements, so a field is a plain element whose value is a property.
    private static Task Type(IPage page, string key, string value) =>
        page.EvaluateAsync("([k, v]) => { document.querySelector('#pwa-m-' + k).value = v; }", new[] { key, value });

    private static Task<string> ValueOf(IPage page, string key) =>
        page.EvalOnSelectorAsync<string>($"#pwa-m-{key}", "e => e.value");

    private async Task<IPage> Open(SettingsApi api)
    {
        var page = await _site.NewPageAsync();
        await page.RouteAsync("**/manifest-editor-test.html", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = Page,
        }));
        await page.RouteAsync("**/umbraco/management/api/v1/baryodev/pwa/**", route => api.Handle(route));
        await page.GotoAsync("/manifest-editor-test.html");
        await page.Locator("#pwa-m-save").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        return page;
    }

    private sealed class SettingsApi
    {
        private readonly object _gate = new();

        public long Revision { get; set; } = 3;
        public Dictionary<string, string?> Stored { get; } = new();
        public Func<IRequest, (int Status, object Body)>? Put { get; set; }
        public Task? PutGate { get; init; }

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
                object view;
                lock (_gate)
                {
                    view = new
                    {
                        revision = Revision,
                        stored = Stored.Count == 0 ? null : new Dictionary<string, string?>(Stored),
                        config = Config,
                        effective = Config,
                    };
                }

                await Fulfill(route, 200, view);
            }
            else if (request.Method == "PUT")
            {
                if (PutGate is not null) await PutGate;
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

                    Revision++;
                }

                await Fulfill(route, 200, new { revision = Revision, warnings = Array.Empty<string>() });
            }
            else
            {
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
