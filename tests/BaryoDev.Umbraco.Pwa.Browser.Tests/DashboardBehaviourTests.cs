using System.Text.Json;
using Microsoft.Playwright;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Browser.Tests;

/// <summary>
/// Executes the shipped dashboard against a browser DOM instead of inspecting its source text.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public class DashboardBehaviourTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly LiveSiteFixture _site;

    public DashboardBehaviourTests(LiveSiteFixture site) => _site = site;

    [Fact]
    public async Task A_normal_row_renders_as_expected()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Rows = new object[]
            {
                new
                {
                    deviceId = "device-123456",
                    platform = "android",
                    installed = true,
                    displayMode = "standalone",
                    launchCount = 3,
                    installedAt = "2026-08-26T10:00:00Z",
                    lastSeenAt = "2026-08-26T11:00:00Z",
                },
            },
        });

        var row = page.Locator("baryodev-pwa-dashboard tbody tr").First;
        await row.WaitForAsync();

        (await row.InnerTextAsync()).ShouldContain("device-12345...");
        (await row.InnerTextAsync()).ShouldContain("android");
        (await row.InnerTextAsync()).ShouldContain("standalone");
        (await row.Locator("uui-tag[color='positive']").CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Hostile_row_values_are_text_and_do_not_create_dom_or_handlers()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Rows = new object[]
            {
                new
                {
                    deviceId = "<img src=x onerror=window.__xss=1>",
                    platform = "<svg onload=window.__xss=2>",
                    installed = false,
                    displayMode = "<b title='x'>markup</b>",
                    launchCount = "<iframe src='x' onload=window.__xss=3>",
                    installedAt = "<script>window.__xss=4</script>",
                    lastSeenAt = "<b onclick=window.__xss=5>markup</b>",
                },
            },
        });

        var row = page.Locator("baryodev-pwa-dashboard tbody tr").First;
        await row.WaitForAsync();

        (await row.Locator("img, svg, b, script, iframe").CountAsync()).ShouldBe(0);
        (await row.Locator("td").CountAsync()).ShouldBe(7);
        (await page.EvaluateAsync<bool>("() => window.__xss === undefined")).ShouldBeTrue();
        (await row.InnerTextAsync()).ShouldContain("<svg onload=window.__xss=2>");
        (await row.InnerTextAsync()).ShouldContain("<b title='x'>markup</b>");
    }

    [Fact]
    public async Task Empty_response_shows_the_empty_state()
    {
        var page = await OpenDashboard(new DashboardResponses { Rows = Array.Empty<object>() });

        var empty = page.Locator("baryodev-pwa-dashboard .pwa-empty");
        await empty.WaitForAsync();

        (await empty.InnerTextAsync()).ShouldContain("Nothing recorded yet.");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Weekly_chart_renders_a_bar_per_week_the_api_returns()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Weekly = new object[]
            {
                new { weekStart = "2026-11-09", count = 0 },
                new { weekStart = "2026-11-16", count = 2 },
                new { weekStart = "2026-11-23", count = 5 },
            },
        });

        var chart = page.Locator("baryodev-pwa-dashboard .pwa-chart svg");
        await chart.WaitForAsync();

        (await chart.Locator("rect.bar").CountAsync()).ShouldBe(3);
        var label = await chart.GetAttributeAsync("aria-label");
        label.ShouldNotBeNull();
        label.ShouldContain("7 in total");
        label.ShouldContain("Week of 2026-11-23: 5");
        (await page.Locator("baryodev-pwa-dashboard .pwa-chart-empty").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Weekly_chart_shows_the_empty_state_when_every_week_is_zero()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Weekly = new object[]
            {
                new { weekStart = "2026-11-16", count = 0 },
                new { weekStart = "2026-11-23", count = 0 },
            },
        });

        var empty = page.Locator("baryodev-pwa-dashboard .pwa-chart-empty");
        await empty.WaitForAsync();

        (await empty.InnerTextAsync()).ShouldContain("No installs in the last 2 weeks.");
        (await page.Locator("baryodev-pwa-dashboard .pwa-chart svg").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_failed_weekly_call_leaves_the_table_and_summary_and_marks_the_chart_unavailable()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            WeeklyStatus = 500,
            Summary = new
            {
                installed = 1,
                totalDevices = 1,
                activeLast30Days = 1,
                byPlatform = new { },
            },
            Rows = new object[]
            {
                new
                {
                    deviceId = "device-123456",
                    platform = "android",
                    installed = true,
                    displayMode = "standalone",
                    launchCount = 3,
                    installedAt = "2026-08-26T10:00:00Z",
                    lastSeenAt = "2026-08-26T11:00:00Z",
                },
            },
        });

        var unavailable = page.Locator("baryodev-pwa-dashboard .pwa-chart-unavailable");
        await unavailable.WaitForAsync();

        (await unavailable.InnerTextAsync()).ShouldContain("Weekly installs are unavailable.");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(1);
        (await page.Locator("baryodev-pwa-dashboard .pwa-stats").CountAsync()).ShouldBe(1);
        (await page.Locator("#retry").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task First_page_shows_the_servers_items_and_the_range_line()
    {
        var page = await OpenDashboard(new DashboardResponses { Rows = Devices(5), PageSize = 2 });

        await page.Locator("baryodev-pwa-dashboard tbody tr").First.WaitForAsync();

        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(2);
        (await page.Locator("baryodev-pwa-dashboard #pwa-range").InnerTextAsync())
            .ShouldBe("Showing 1 to 2 of 5");
    }

    [Fact]
    public async Task Next_requests_skip_equal_to_take_and_shows_page_two()
    {
        var page = await OpenDashboard(new DashboardResponses { Rows = Devices(5), PageSize = 2 });
        var skips = new List<string?>();
        page.Request += (_, r) =>
        {
            if (r.Url.Contains("/installs/page"))
            {
                lock (skips)
                {
                    skips.Add(System.Web.HttpUtility.ParseQueryString(new Uri(r.Url).Query)["skip"]);
                }
            }
        };

        await page.Locator("baryodev-pwa-dashboard #pwa-next").ClickAsync();
        await page.Locator("baryodev-pwa-dashboard #pwa-range")
            .Filter(new() { HasTextString = "Showing 3 to 4 of 5" }).WaitForAsync();

        lock (skips)
        {
            skips.ShouldBe(new List<string?> { "2" });
        }
        (await page.Locator("baryodev-pwa-dashboard tbody tr").First.InnerTextAsync())
            .ShouldContain("device-003-a");
        // Paging reloads the table only; the stats stay.
        (await page.Locator("baryodev-pwa-dashboard .pwa-stats").CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Previous_is_disabled_on_page_one_and_Next_on_the_last_page()
    {
        var page = await OpenDashboard(new DashboardResponses { Rows = Devices(3), PageSize = 2 });
        var prev = page.Locator("baryodev-pwa-dashboard #pwa-prev");
        var next = page.Locator("baryodev-pwa-dashboard #pwa-next");
        await next.WaitForAsync();

        (await prev.GetAttributeAsync("disabled")).ShouldNotBeNull();
        (await next.GetAttributeAsync("disabled")).ShouldBeNull();
        (await next.GetAttributeAsync("aria-label")).ShouldBe("Next page");

        await next.ClickAsync();
        await page.Locator("baryodev-pwa-dashboard #pwa-range")
            .Filter(new() { HasTextString = "Showing 3 to 3 of 3" }).WaitForAsync();

        (await next.GetAttributeAsync("disabled")).ShouldNotBeNull();
        (await prev.GetAttributeAsync("disabled")).ShouldBeNull();
    }

    [Fact]
    public async Task Zero_devices_shows_the_empty_state_without_a_pager()
    {
        var page = await OpenDashboard(new DashboardResponses { Rows = Array.Empty<object>() });

        var empty = page.Locator("baryodev-pwa-dashboard .pwa-empty");
        await empty.WaitForAsync();

        (await empty.InnerTextAsync()).ShouldContain("Nothing recorded yet.");
        (await page.Locator("baryodev-pwa-dashboard #pwa-next").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Api_error_shows_the_error_state()
    {
        var page = await OpenDashboard(new DashboardResponses { Status = 500 });

        var empty = page.Locator("baryodev-pwa-dashboard .pwa-empty");
        await empty.WaitForAsync();

        (await empty.InnerTextAsync()).ShouldContain("Request failed (500).");
        (await page.Locator("#retry").CountAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Unauthorized_dashboard_response_explains_the_access_failure(int status)
    {
        var page = await OpenDashboard(new DashboardResponses { Status = status });

        var empty = page.Locator("baryodev-pwa-dashboard .pwa-empty");
        await empty.WaitForAsync();

        (await empty.InnerTextAsync()).ShouldContain("You do not have access to the Settings section.");
    }

    [Fact]
    public async Task Loading_state_is_visible_until_api_responses_complete()
    {
        var responses = new DashboardResponses { Release = new TaskCompletionSource() };
        var page = await OpenDashboard(responses, waitForResponses: false);

        (await page.Locator("baryodev-pwa-dashboard uui-loader-bar").CountAsync()).ShouldBe(1);

        responses.Release!.SetResult();
        await page.Locator("baryodev-pwa-dashboard .pwa-empty").WaitForAsync();
    }

    [Fact]
    public async Task Readiness_panel_renders_a_blocking_failure_as_not_installable()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Readiness = new
            {
                installable = false,
                checks = new[]
                {
                    new { name = "Manifest", passed = false, detail = "The manifest is missing.", advisory = false },
                },
            },
        });

        var panel = page.Locator("baryodev-pwa-dashboard .pwa-ready.bad");
        await panel.WaitForAsync();

        (await panel.InnerTextAsync()).ShouldContain("This site is not installable yet.");
        (await panel.InnerTextAsync()).ShouldContain("The manifest is missing.");
    }

    [Fact]
    public async Task Requests_carry_the_token_from_the_backoffice_auth_context()
    {
        var page = await _site.NewPageAsync();
        var authHeaders = new List<string?>();
        var allSent = new TaskCompletionSource();
        // A page with the backoffice import map. Like the real consumer, the stub's asPromise() only
        // resolves once request() has asked for the context.
        await page.RouteAsync("**/backoffice-preview.html", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = "<!doctype html><html><head>" + BackofficeImportMap +
                "<script type=\"module\" src=\"/App_Plugins/BaryoDev.Pwa/dashboard.js\"></script></head>" +
                "<body><baryodev-pwa-dashboard></baryodev-pwa-dashboard></body></html>",
        }));
        await page.RouteAsync("**/umbraco/management/api/v1/baryodev/pwa/**", route =>
        {
            lock (authHeaders)
            {
                authHeaders.Add(route.Request.Headers.GetValueOrDefault("authorization"));
                if (authHeaders.Count == 4)
                {
                    allSent.TrySetResult();
                }
            }

            return Respond(route, new DashboardResponses());
        });

        await page.GotoAsync("/backoffice-preview.html");
        await allSent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        authHeaders.Count.ShouldBe(4);
        authHeaders.ShouldAllBe(h => h == "Bearer stub-token");
    }

    [Fact]
    public async Task The_dashboard_is_an_Umbraco_element_so_the_backoffice_can_mount_it()
    {
        var page = await _site.NewPageAsync();
        // Umbraco 17 and 18 call provideContext() on a dashboard element as they mount it. The stub
        // mixin adds it and records whether the element let the mixin connect.
        await page.RouteAsync("**/backoffice-preview.html", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = "<!doctype html><html><head>" + BackofficeImportMap +
                "<script type=\"module\" src=\"/App_Plugins/BaryoDev.Pwa/dashboard.js\"></script></head>" +
                "<body><baryodev-pwa-dashboard></baryodev-pwa-dashboard></body></html>",
        }));
        await page.RouteAsync(
            "**/umbraco/management/api/v1/baryodev/pwa/**",
            route => Respond(route, new DashboardResponses()));

        await page.GotoAsync("/backoffice-preview.html");
        await page.Locator("baryodev-pwa-dashboard .pwa-grid").WaitForAsync();

        var mounted = await page.EvaluateAsync<bool>("""
            () => {
              const el = document.querySelector("baryodev-pwa-dashboard");
              return typeof el.provideContext === "function" && !!el.provideContext("view", {}) && el.umbConnected === true;
            }
            """);
        mounted.ShouldBeTrue();
    }

    private const string BackofficeImportMap = """
        <script type="importmap">{"imports":{
          "@umbraco-cms/backoffice/context-api":"data:text/javascript,export class UmbContextConsumer{asPromise(){return new Promise(r=>this._r=r)}request(){this._r?.({getLatestToken:async()=>'stub-token'})}}",
          "@umbraco-cms/backoffice/auth":"data:text/javascript,export const UMB_AUTH_CONTEXT='auth'",
          "@umbraco-cms/backoffice/element-api":"data:text/javascript,export const UmbElementMixin=B=>class extends B{connectedCallback(){this.umbConnected=true}provideContext(){return{destroy(){}}}}"
        }}</script>
        """;

    private async Task<IPage> OpenDashboard(
        DashboardResponses responses,
        bool waitForResponses = true)
    {
        var page = await _site.NewPageAsync();
        await page.RouteAsync(
            "**/umbraco/management/api/v1/baryodev/pwa/**",
            route => Respond(route, responses));
        await page.GotoAsync(LiveSiteFixture.DashboardPage);

        if (waitForResponses)
        {
            await page.Locator("baryodev-pwa-dashboard .pwa-grid").WaitForAsync();
        }

        return page;
    }

    private static async Task Respond(IRoute route, DashboardResponses responses)
    {
        if (responses.Release is not null)
        {
            await responses.Release.Task;
        }

        var url = route.Request.Url;
        object body = url.Contains("/summary")
            ? responses.Summary
            : url.Contains("/readiness")
                ? responses.Readiness
                : url.Contains("/installs/weekly")
                    ? responses.Weekly
                    : PageOf(responses, url);

        await route.FulfillAsync(new()
        {
            Status = url.Contains("/installs/weekly") && responses.WeeklyStatus is int ws ? ws : responses.Status,
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(body, JsonOptions),
        });
    }

    // Stands in for installs/page: slices Rows by the skip in the URL, and falls back to PageSize
    // when no take is sent, as the server does with its default.
    private static object PageOf(DashboardResponses responses, string url)
    {
        var rows = ((IEnumerable<object>)responses.Rows).ToArray();
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        var skip = int.TryParse(query["skip"], out var sk) ? sk : 0;
        var take = int.TryParse(query["take"], out var tk) ? tk : responses.PageSize;
        return new { items = rows.Skip(skip).Take(take).ToArray(), total = rows.Length, skip, take };
    }

    private static object[] Devices(int count) => Enumerable.Range(1, count)
        .Select(i => (object)new
        {
            deviceId = $"device-{i:D3}-abcdef",
            platform = "android",
            installed = true,
            displayMode = "standalone",
            launchCount = i,
            installedAt = "2026-08-26T10:00:00Z",
            lastSeenAt = "2026-08-26T11:00:00Z",
        })
        .ToArray();

    private sealed class DashboardResponses
    {
        public int Status { get; init; } = 200;
        public int? WeeklyStatus { get; init; }
        public object Summary { get; init; } = new
        {
            installed = 0,
            totalDevices = 0,
            activeLast30Days = 0,
            byPlatform = new { },
        };
        public object Readiness { get; init; } = new
        {
            installable = true,
            checks = Array.Empty<object>(),
        };
        public object Rows { get; init; } = Array.Empty<object>();
        public int PageSize { get; init; } = 50;
        public object Weekly { get; init; } = Array.Empty<object>();
        public TaskCompletionSource? Release { get; init; }
    }
}
