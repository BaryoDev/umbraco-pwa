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
    public async Task The_shell_spread_renders_one_line_per_version_and_the_unknown_count()
    {
        var twentyOneDaysAgo = DateTime.UtcNow.AddDays(-21).ToString("o");
        var page = await OpenDashboard(new DashboardResponses
        {
            Shells = new object[]
            {
                new { shellVersion = "abc1234", devices = 3, percent = 37.5, activatedAt = twentyOneDaysAgo },
                new { shellVersion = "<img src=x onerror=window.__xss=1>", devices = 2, percent = 25.0, activatedAt = (string?)null },
                new { shellVersion = (string?)null, devices = 3, percent = 37.5, activatedAt = (string?)null },
            },
        });

        var lines = page.Locator("baryodev-pwa-dashboard .pwa-shells p");
        await lines.First.WaitForAsync();

        (await lines.CountAsync()).ShouldBe(3);
        (await lines.Nth(0).InnerTextAsync())
            .ShouldBe("38% of installed devices are on shell abc1234, activated 21 days ago");
        (await lines.Nth(1).InnerTextAsync())
            .ShouldBe("25% of installed devices are on shell <img src=x onerror=window.__xss=1>");
        (await lines.Nth(2).InnerTextAsync())
            .ShouldBe("3 installed devices have not reported a shell version.");
        (await page.Locator("baryodev-pwa-dashboard .pwa-shells img").CountAsync()).ShouldBe(0);
        (await page.EvaluateAsync<bool>("() => window.__xss === undefined")).ShouldBeTrue();
    }

    [Fact]
    public async Task A_failed_shells_call_leaves_the_rest_of_the_dashboard_in_place()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            ShellsStatus = 500,
            Rows = Devices(2),
            Weekly = new object[] { new { weekStart = "2026-11-23", count = 5 } },
        });

        var note = page.Locator("baryodev-pwa-dashboard .pwa-shells-unavailable");
        await note.WaitForAsync();

        (await note.InnerTextAsync()).ShouldContain("Shell versions are unavailable.");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(2);
        (await page.Locator("baryodev-pwa-dashboard .pwa-stats").CountAsync()).ShouldBe(1);
        (await page.Locator("baryodev-pwa-dashboard .pwa-chart svg").CountAsync()).ShouldBe(1);
        (await page.Locator("#retry").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task The_funnel_shows_four_rows_with_conversion_and_the_ios_note_in_visible_text()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Funnel = new
            {
                enabled = true,
                installedOnly = false,
                eligible = 400,
                prompted = 200,
                dismissed = 150,
                accepted = 20,
                devicesWithoutPromptApi = 37,
            },
        });

        var rows = page.Locator("baryodev-pwa-dashboard .pwa-funnel-row");
        await rows.First.WaitForAsync();

        (await rows.CountAsync()).ShouldBe(4);
        (await rows.Nth(0).InnerTextAsync()).ShouldContain("400");
        (await rows.Nth(1).InnerTextAsync()).ShouldContain("200 (50% of eligible)");
        (await rows.Nth(2).InnerTextAsync()).ShouldContain("150 (75% of prompted)");
        (await rows.Nth(3).InnerTextAsync()).ShouldContain("20 (10% of prompted)");

        var note = page.Locator("baryodev-pwa-dashboard .pwa-funnel-ios");
        (await note.IsVisibleAsync()).ShouldBeTrue();
        var text = await note.InnerTextAsync();
        text.ShouldContain("Only browsers that offer an install prompt");
        text.ShouldContain("iOS");
        text.ShouldContain("37 tracked devices have no recorded install prompt event");
        (await page.Locator("baryodev-pwa-dashboard .pwa-funnel-installed-only").CountAsync()).ShouldBe(0);
        (await page.Locator("baryodev-pwa-dashboard .pwa-funnel [title], baryodev-pwa-dashboard .pwa-funnel title").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task The_funnel_says_dismissals_are_not_counted_when_only_installs_are_stored()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Funnel = new { enabled = true, installedOnly = true, eligible = 1, prompted = 1, dismissed = 0, accepted = 1, devicesWithoutPromptApi = 0 },
        });

        var note = page.Locator("baryodev-pwa-dashboard .pwa-funnel-installed-only");
        await note.WaitForAsync();

        (await note.InnerTextAsync()).ShouldContain("Dismissals cannot be counted");
    }

    [Fact]
    public async Task With_the_funnel_off_one_line_says_how_to_turn_it_on_and_there_is_no_chart()
    {
        var page = await OpenDashboard(new DashboardResponses());

        var off = page.Locator("baryodev-pwa-dashboard .pwa-funnel-off");
        await off.WaitForAsync();

        (await off.InnerTextAsync()).ShouldContain("TrackInstallFunnel");
        (await page.Locator("baryodev-pwa-dashboard .pwa-funnel-row").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_failed_funnel_call_leaves_the_rest_of_the_dashboard_in_place()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            FunnelStatus = 500,
            Rows = Devices(2),
            Weekly = new object[] { new { weekStart = "2026-11-23", count = 5 } },
        });

        var note = page.Locator("baryodev-pwa-dashboard .pwa-funnel-unavailable");
        await note.WaitForAsync();

        (await note.InnerTextAsync()).ShouldContain("The install funnel is unavailable.");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(2);
        (await page.Locator("baryodev-pwa-dashboard .pwa-stats").CountAsync()).ShouldBe(1);
        (await page.Locator("baryodev-pwa-dashboard .pwa-chart svg").CountAsync()).ShouldBe(1);
        (await page.Locator("#retry").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Offline_use_shows_this_months_totals_and_the_platform_split_as_text()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Offline = new
            {
                enabled = true,
                month = "2026-11",
                offlineLaunches = 1200,
                cacheServed = 4200,
                devices = 3,
                byPlatform = new object[]
                {
                    new { platform = "android", offlineLaunches = 1000, cacheServed = 3000 },
                    new { platform = "<img src=x onerror=window.__xss=1>", offlineLaunches = 200, cacheServed = 1200 },
                },
            },
        });

        var box = page.Locator("baryodev-pwa-dashboard .pwa-offline");
        await box.Locator(".pwa-offline-total").WaitForAsync();

        var total = await box.Locator(".pwa-offline-total").InnerTextAsync();
        total.ShouldContain("1,200 offline launches");
        total.ShouldContain("4,200 requests");
        total.ShouldContain("2026-11");
        total.ShouldContain("3 devices");
        var platforms = box.Locator(".pwa-offline-platform");
        (await platforms.CountAsync()).ShouldBe(2);
        (await platforms.Nth(0).InnerTextAsync()).ShouldStartWith("android:");
        (await platforms.Nth(1).InnerTextAsync()).ShouldContain("<img src=x onerror=window.__xss=1>");
        (await box.Locator("img").CountAsync()).ShouldBe(0);
        (await page.EvaluateAsync<bool>("() => window.__xss === undefined")).ShouldBeTrue();
        (await page.Locator("baryodev-pwa-dashboard .pwa-offline-off").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task With_offline_use_off_one_line_says_how_to_turn_it_on()
    {
        var page = await OpenDashboard(new DashboardResponses());

        var off = page.Locator("baryodev-pwa-dashboard .pwa-offline-off");
        await off.WaitForAsync();

        var text = await off.InnerTextAsync();
        text.ShouldContain("BaryoDev:Pwa:TrackInstalls");
        text.ShouldContain("BaryoDev:Pwa:TrackOfflineUse");
        (await page.Locator("baryodev-pwa-dashboard .pwa-offline-total").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_failed_offline_call_leaves_the_rest_of_the_dashboard_in_place()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            OfflineStatus = 500,
            Rows = Devices(2),
            Weekly = new object[] { new { weekStart = "2026-11-23", count = 5 } },
        });

        var note = page.Locator("baryodev-pwa-dashboard .pwa-offline-unavailable");
        await note.WaitForAsync();

        (await note.InnerTextAsync()).ShouldContain("Offline use is unavailable.");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(2);
        (await page.Locator("baryodev-pwa-dashboard .pwa-stats").CountAsync()).ShouldBe(1);
        (await page.Locator("baryodev-pwa-dashboard .pwa-chart svg").CountAsync()).ShouldBe(1);
        (await page.Locator("#retry").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Retention_states_its_window_in_each_line_and_the_cohort_size()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Retention = new
            {
                enabled = true,
                cohort = 8,
                day7 = new { day = 7, eligible = 8, retained = 5 },
                day30 = new { day = 30, eligible = 2, retained = 1 },
                medianActiveDaysFirst30 = 4.5,
            },
        });

        var box = page.Locator("baryodev-pwa-dashboard .pwa-retention");
        await box.Locator(".pwa-retention-day7").WaitForAsync();

        (await box.Locator(".pwa-retention-day7").InnerTextAsync())
            .ShouldContain("Day 7: 5 of 8 installs opened the app again 7 or more days after installing");
        (await box.Locator(".pwa-retention-day30").InnerTextAsync())
            .ShouldContain("Day 30: 1 of 2 installs opened the app again 30 or more days after installing");
        (await box.Locator(".pwa-retention-cohort").InnerTextAsync())
            .ShouldContain("8 installs made since active-day tracking was turned on");
        var median = await box.Locator(".pwa-retention-median").InnerTextAsync();
        median.ShouldContain("days 1 to 29");
        median.ShouldContain("4.5");
        median.ShouldContain("installs at least 30 days old");
        (await box.Locator("[title]").CountAsync()).ShouldBe(0);
        (await page.Locator("baryodev-pwa-dashboard .pwa-retention-off").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_missing_median_says_no_install_is_30_days_old_yet()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Retention = new
            {
                enabled = true,
                cohort = 1,
                day7 = new { day = 7, eligible = 0, retained = 0 },
                day30 = new { day = 30, eligible = 0, retained = 0 },
                medianActiveDaysFirst30 = (double?)null,
            },
        });

        var median = page.Locator("baryodev-pwa-dashboard .pwa-retention-median");
        await median.WaitForAsync();

        (await median.InnerTextAsync()).ShouldContain("not yet known, no install is 30 days old");
    }

    [Fact]
    public async Task With_retention_off_one_line_says_how_to_turn_it_on()
    {
        var page = await OpenDashboard(new DashboardResponses());

        var off = page.Locator("baryodev-pwa-dashboard .pwa-retention-off");
        await off.WaitForAsync();

        (await off.InnerTextAsync()).ShouldContain("TrackActiveDays");
        (await off.InnerTextAsync()).ShouldContain("TrackInstalls");
        (await page.Locator("baryodev-pwa-dashboard .pwa-retention-day7").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_failed_retention_call_leaves_the_rest_of_the_dashboard_in_place()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            RetentionStatus = 500,
            Rows = Devices(2),
            Weekly = new object[] { new { weekStart = "2026-11-23", count = 5 } },
        });

        var note = page.Locator("baryodev-pwa-dashboard .pwa-retention-unavailable");
        await note.WaitForAsync();

        (await note.InnerTextAsync()).ShouldContain("Retention is unavailable.");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(2);
        (await page.Locator("baryodev-pwa-dashboard .pwa-stats").CountAsync()).ShouldBe(1);
        (await page.Locator("#retry").CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task The_installed_and_active_tiles_state_what_they_count_and_their_window()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Summary = new
            {
                installed = 12,
                totalDevices = 40,
                activeLast30Days = 9,
                byPlatform = new Dictionary<string, int> { ["android"] = 12 },
            },
        });

        var stats = page.Locator("baryodev-pwa-dashboard .pwa-stats");
        await stats.WaitForAsync();
        var text = await stats.InnerTextAsync();

        text.ShouldContain("every browser that ever installed the app; uninstalls cannot be seen");
        text.ShouldContain("9 of 12 installs seen in the last 30 days");
        text.ShouldContain("12");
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
    public async Task Toggling_Installed_only_on_page_two_sends_installedOnly_with_skip_zero_and_shows_page_one()
    {
        var page = await OpenDashboard(new DashboardResponses
        {
            Rows = Devices(6, i => i % 2 == 1),
            PageSize = 2,
        });
        var urls = new List<string>();
        page.Request += (_, r) =>
        {
            if (r.Url.Contains("/installs/page"))
            {
                lock (urls)
                {
                    urls.Add(r.Url);
                }
            }
        };

        await page.Locator("baryodev-pwa-dashboard #pwa-next").ClickAsync();
        await RangeIs(page, "Showing 3 to 4 of 6");
        await SetInstalledOnly(page);
        await RangeIs(page, "Showing 1 to 2 of 3");

        string last;
        lock (urls)
        {
            last = urls[^1];
        }
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(last).Query);
        query["installedOnly"].ShouldBe("true");
        query["skip"].ShouldBe("0");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").First.InnerTextAsync())
            .ShouldContain("device-001-a");
    }

    [Fact]
    public async Task A_slow_page_two_response_arriving_after_a_toggle_does_not_replace_the_table()
    {
        var gate = new TaskCompletionSource();
        var page = await OpenDashboard(new DashboardResponses
        {
            Rows = Devices(6, i => i % 2 == 1),
            PageSize = 2,
            PageGate = url => url.Contains("skip=2") ? gate.Task : Task.CompletedTask,
        });

        await page.Locator("baryodev-pwa-dashboard #pwa-next").ClickAsync();
        await SetInstalledOnly(page);
        await RangeIs(page, "Showing 1 to 2 of 3");

        var late = page.WaitForResponseAsync(r => r.Url.Contains("skip=2"));
        gate.SetResult();
        await late;
        await page.WaitForTimeoutAsync(200);

        (await page.Locator("baryodev-pwa-dashboard #pwa-range").InnerTextAsync())
            .ShouldBe("Showing 1 to 2 of 3");
        (await page.Locator("baryodev-pwa-dashboard tbody tr").First.InnerTextAsync())
            .ShouldContain("device-001-a");
    }

    [Fact]
    public async Task A_failed_page_call_leaves_the_stats_and_weekly_chart_in_place()
    {
        var responses = new DashboardResponses
        {
            Rows = Devices(5),
            PageSize = 2,
            Weekly = new object[] { new { weekStart = "2026-11-23", count = 5 } },
        };
        var page = await OpenDashboard(responses);
        await page.Locator("baryodev-pwa-dashboard #pwa-next").WaitForAsync();

        responses.PageStatus = 500;
        await page.Locator("baryodev-pwa-dashboard #pwa-next").ClickAsync();
        var error = page.Locator("baryodev-pwa-dashboard .pwa-page-error");
        await error.WaitForAsync();

        (await error.InnerTextAsync()).ShouldContain("Request failed (500).");
        (await page.Locator("baryodev-pwa-dashboard .pwa-stats").CountAsync()).ShouldBe(1);
        (await page.Locator("baryodev-pwa-dashboard .pwa-chart svg").CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task An_empty_page_with_a_total_steps_back_to_the_last_page_with_rows()
    {
        var responses = new DashboardResponses { Rows = Devices(10), PageSize = 2 };
        var page = await OpenDashboard(responses);
        var next = page.Locator("baryodev-pwa-dashboard #pwa-next");
        await next.WaitForAsync();
        await next.ClickAsync();
        await RangeIs(page, "Showing 3 to 4 of 10");
        await next.ClickAsync();
        await RangeIs(page, "Showing 5 to 6 of 10");

        // Rows are deleted, so skip=6 is now past the end.
        responses.Rows = Devices(3);
        await next.ClickAsync();
        await RangeIs(page, "Showing 3 to 3 of 3");

        (await page.Locator("baryodev-pwa-dashboard tbody tr").CountAsync()).ShouldBe(1);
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
                if (authHeaders.Count == 8)
                {
                    allSent.TrySetResult();
                }
            }

            return Respond(route, new DashboardResponses());
        });

        await page.GotoAsync("/backoffice-preview.html");
        await allSent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        authHeaders.Count.ShouldBe(8);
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
        var isPage = url.Contains("/installs/page");
        if (isPage && responses.PageGate is not null)
        {
            await responses.PageGate(url);
        }

        object body = url.Contains("/summary")
            ? responses.Summary
            : url.Contains("/readiness")
                ? responses.Readiness
                : url.Contains("/installs/weekly")
                    ? responses.Weekly
                    : url.Contains("/installs/shells")
                        ? responses.Shells
                        : url.Contains("/installs/funnel")
                            ? responses.Funnel
                            : url.Contains("/installs/offline")
                                ? responses.Offline
                                : url.Contains("/installs/retention")
                                    ? responses.Retention
                                    : PageOf(responses, url);

        await route.FulfillAsync(new()
        {
            Status = url.Contains("/installs/weekly") && responses.WeeklyStatus is int ws
                ? ws
                : url.Contains("/installs/shells") && responses.ShellsStatus is int ss
                    ? ss
                    : url.Contains("/installs/funnel") && responses.FunnelStatus is int fs
                        ? fs
                        : url.Contains("/installs/offline") && responses.OfflineStatus is int os
                            ? os
                            : url.Contains("/installs/retention") && responses.RetentionStatus is int rs
                                ? rs
                                : isPage && responses.PageStatus is int ps ? ps : responses.Status,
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
        if (query["installedOnly"] == "true")
        {
            rows = rows
                .Where(r => JsonSerializer.SerializeToElement(r, JsonOptions).GetProperty("installed").GetBoolean())
                .ToArray();
        }

        var skip = int.TryParse(query["skip"], out var sk) ? sk : 0;
        var take = int.TryParse(query["take"], out var tk) ? tk : responses.PageSize;
        return new { items = rows.Skip(skip).Take(take).ToArray(), total = rows.Length, skip, take };
    }

    private static Task RangeIs(IPage page, string text) =>
        page.Locator("baryodev-pwa-dashboard #pwa-range")
            .Filter(new() { HasTextString = text }).WaitForAsync();

    // The preview page has no real uui-toggle, so set the state and fire the change it would.
    private static Task SetInstalledOnly(IPage page) => page.EvaluateAsync("""
        () => {
          const t = document.querySelector("#installed-only");
          t.checked = true;
          t.dispatchEvent(new Event("change", { bubbles: true }));
        }
        """);

    private static object[] Devices(int count, Func<int, bool>? installed = null) => Enumerable.Range(1, count)
        .Select(i => (object)new
        {
            deviceId = $"device-{i:D3}-abcdef",
            platform = "android",
            installed = installed?.Invoke(i) ?? true,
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
        public int? ShellsStatus { get; init; }
        public object Shells { get; init; } = Array.Empty<object>();
        public int? RetentionStatus { get; init; }
        public object Retention { get; init; } = new
        {
            enabled = false,
            cohort = 0,
            day7 = new { day = 7, eligible = 0, retained = 0 },
            day30 = new { day = 30, eligible = 0, retained = 0 },
            medianActiveDaysFirst30 = (double?)null,
        };
        public int? OfflineStatus { get; init; }
        public object Offline { get; init; } = new
        {
            enabled = false,
            month = "2026-11",
            offlineLaunches = 0,
            cacheServed = 0,
            devices = 0,
            byPlatform = Array.Empty<object>(),
        };
        public int? FunnelStatus { get; init; }
        public object Funnel { get; init; } = new
        {
            enabled = false,
            installedOnly = false,
            eligible = 0,
            prompted = 0,
            dismissed = 0,
            accepted = 0,
            devicesWithoutPromptApi = 0,
        };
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
        public object Rows { get; set; } = Array.Empty<object>();
        public int? PageStatus { get; set; }
        public Func<string, Task>? PageGate { get; init; }
        public int PageSize { get; init; } = 50;
        public object Weekly { get; init; } = Array.Empty<object>();
        public TaskCompletionSource? Release { get; init; }
    }
}
