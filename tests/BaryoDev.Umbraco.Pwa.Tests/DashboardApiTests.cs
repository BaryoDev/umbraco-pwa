using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using BaryoDev.Umbraco.Pwa.Persistence;
using Shouldly;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The controller behind the backoffice dashboard.
/// </summary>
/// <remarks>
/// <see cref="BackofficeAccessTests"/> proves an anonymous caller is refused and that the routes
/// are registered. The services underneath are covered separately. What was missing until these
/// tests is the layer between: the action bodies themselves never ran, so a rename, a wrong
/// return type or a broken query binding would have shipped with a green suite and an empty
/// dashboard.
///
/// The controller is exercised directly rather than over HTTP because Umbraco's management API
/// authenticates through OpenIddict, and the password grant is disabled, so acquiring a token in
/// tests would mean driving an authorization-code flow with PKCE. That would test Umbraco's
/// login rather than this package. Authorization is already asserted separately; what these
/// pin is that each action returns 200 with the payload the dashboard reads.
/// </remarks>
[Collection(UmbracoCollection.Name)]
public class DashboardApiTests
{
    private readonly UmbracoSiteFixture _site;

    public DashboardApiTests(UmbracoSiteFixture site) => _site = site;

    private PwaInstallsController Controller()
    {
        var controller = new PwaInstallsController(
            _site.Resolve<IPwaInstallService>(),
            _site.Resolve<IPwaReadinessService>());

        // Readiness reads Request, so the controller needs a context to run at all.
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        controller.ControllerContext = new ControllerContext { HttpContext = context };

        return controller;
    }

    private static T Body<T>(IActionResult result) where T : class
    {
        var ok = result.ShouldBeOfType<OkObjectResult>();
        ok.StatusCode.ShouldBe(StatusCodes.Status200OK);
        ok.Value.ShouldNotBeNull();

        // Assignability rather than an exact type: the actions return the interface the service
        // declares, and pinning the concrete list type would break on an implementation detail.
        return (ok.Value as T)
            .ShouldNotBeNull($"expected a body assignable to {typeof(T).Name}, got {ok.Value!.GetType().Name}");
    }

    private Task Report(string deviceId, bool installed, string platform = "android") =>
        _site.ReportAsync(new
        {
            deviceId,
            displayMode = installed ? "standalone" : "browser",
            platform,
            installed,
        });

    [Fact]
    public async Task Summary_returns_the_counts_the_dashboard_renders()
    {
        var before = Body<PwaInstallSummary>(await Controller().Summary(default));

        await Report($"summary-{Guid.NewGuid():N}", installed: true);

        var after = Body<PwaInstallSummary>(await Controller().Summary(default));

        after.Installed.ShouldBe(before.Installed + 1);
        after.TotalDevices.ShouldBe(before.TotalDevices + 1);
    }

    [Fact]
    public async Task Retention_returns_the_shape_the_dashboard_reads()
    {
        // The fixture site runs with TrackActiveDays off, as the package does by default.
        var retention = Body<PwaRetention>(await Controller().Retention(default));

        retention.Enabled.ShouldBeFalse();
        retention.Cohort.ShouldBe(0);
        retention.Day7.Day.ShouldBe(7);
        retention.Day30.Day.ShouldBe(30);
        retention.MedianActiveDaysFirst30.ShouldBeNull();
    }

    [Fact]
    public async Task Installs_returns_rows_including_one_just_reported()
    {
        var id = $"row-{Guid.NewGuid():N}";
        await Report(id, installed: true);

        var rows = Body<IEnumerable<PwaInstallModel>>(await Controller().Installs());

        rows.ShouldContain(r => r.DeviceId == id);
    }

    [Fact]
    public async Task The_installedOnly_flag_is_honoured_by_the_action()
    {
        // The query parameter is bound by MVC in production, so a rename here breaks the
        // dashboard's filter toggle silently. This pins the action's own handling of it.
        var browserOnly = $"browser-{Guid.NewGuid():N}";
        await Report(browserOnly, installed: false);

        var all = Body<IEnumerable<PwaInstallModel>>(await Controller().Installs(installedOnly: false));
        var installedOnly = Body<IEnumerable<PwaInstallModel>>(await Controller().Installs(installedOnly: true));

        all.ShouldContain(r => r.DeviceId == browserOnly);
        installedOnly.ShouldNotContain(r => r.DeviceId == browserOnly);
    }

    [Fact]
    public async Task InstallsPage_returns_consecutive_pages_in_GetAllAsync_order()
    {
        for (var i = 0; i < 3; i++) await Report($"page-{Guid.NewGuid():N}", installed: true);

        var all = await _site.Resolve<IPwaInstallService>().GetAllAsync(installedOnly: false);
        var first = Body<PwaInstallPage>(await Controller().InstallsPage(skip: 0, take: 2));
        var second = Body<PwaInstallPage>(await Controller().InstallsPage(skip: 2, take: 2));

        first.Items.Count.ShouldBe(2);
        second.Items.Count.ShouldBe(2);
        first.Items.Select(r => r.DeviceId).ShouldBe(all.Take(2).Select(r => r.DeviceId));
        second.Items.Select(r => r.DeviceId).ShouldBe(all.Skip(2).Take(2).Select(r => r.DeviceId));
        first.Items.Select(r => r.DeviceId).Intersect(second.Items.Select(r => r.DeviceId)).ShouldBeEmpty();
        first.Items.Concat(second.Items).Select(r => r.LastSeenAt).ShouldBe(
            first.Items.Concat(second.Items).Select(r => r.LastSeenAt).OrderByDescending(d => d));
    }

    [Fact]
    public async Task InstallsPage_total_counts_all_rows_not_just_the_page()
    {
        await Report($"total-{Guid.NewGuid():N}", installed: true);
        await Report($"total-{Guid.NewGuid():N}", installed: false);

        var all = await _site.Resolve<IPwaInstallService>().GetAllAsync(installedOnly: false);
        var page = Body<PwaInstallPage>(await Controller().InstallsPage(skip: 0, take: 1));

        page.Items.Count.ShouldBe(1);
        page.Total.ShouldBe(all.Count);
        page.Skip.ShouldBe(0);
        page.Take.ShouldBe(1);

        var beyond = Body<PwaInstallPage>(await Controller().InstallsPage(skip: all.Count + 10, take: 5));
        beyond.Items.ShouldBeEmpty();
        beyond.Total.ShouldBe(all.Count);
    }

    [Fact]
    public async Task InstallsPage_honours_installedOnly_in_rows_and_total()
    {
        var browserOnly = $"pagebrowser-{Guid.NewGuid():N}";
        await Report(browserOnly, installed: false);
        await Report($"pageinstalled-{Guid.NewGuid():N}", installed: true);

        var installed = await _site.Resolve<IPwaInstallService>().GetAllAsync(installedOnly: true);
        var page = Body<PwaInstallPage>(await Controller().InstallsPage(skip: 0, take: 500, installedOnly: true));

        page.Total.ShouldBe(installed.Count);
        page.Items.ShouldAllBe(r => r.Installed);
        page.Items.ShouldNotContain(r => r.DeviceId == browserOnly);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(100000, 500)]
    public async Task InstallsPage_clamps_take_to_1_through_500(int requested, int expected)
    {
        await Report($"clamp-{Guid.NewGuid():N}", installed: true);

        var page = Body<PwaInstallPage>(await Controller().InstallsPage(skip: 0, take: requested));

        page.Take.ShouldBe(expected);
        page.Items.Count.ShouldBeLessThanOrEqualTo(expected);
        if (expected == 1) page.Items.Count.ShouldBe(1);
    }

    [Fact]
    public async Task InstallsPage_rejects_a_negative_skip_with_400()
    {
        var result = await Controller().InstallsPage(skip: -1);

        result.ShouldBeOfType<BadRequestObjectResult>().StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
    }

    private static DateTime CurrentMonday()
    {
        var today = DateTime.UtcNow.Date;
        return today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
    }

    private void Seed(DateTime? installedAt, bool installed = true)
    {
        var now = DateTime.UtcNow;
        using var scope = _site.Resolve<IScopeProvider>().CreateScope(autoComplete: true);
        scope.Database.Insert(new PwaInstallDto
        {
            DeviceId = $"weekly-{Guid.NewGuid():N}",
            Platform = "android",
            DisplayMode = installed ? "standalone" : "browser",
            Installed = installed,
            FirstSeenAt = now,
            LastSeenAt = now,
            InstalledAt = installedAt,
            LaunchCount = 1,
        });
    }

    private async Task<Dictionary<DateOnly, int>> Weekly(int weeks = 12) =>
        Body<IEnumerable<PwaInstallWeek>>(await Controller().WeeklyInstalls(weeks))
            .ToDictionary(w => w.WeekStart, w => w.Count);

    [Fact]
    public async Task Weekly_installs_lists_every_week_oldest_first_starting_on_a_monday()
    {
        var weeks = Body<IEnumerable<PwaInstallWeek>>(await Controller().WeeklyInstalls(12)).ToList();

        weeks.Count.ShouldBe(12);
        weeks.ShouldAllBe(w => w.WeekStart.DayOfWeek == DayOfWeek.Monday);
        weeks.Select(w => w.WeekStart).ShouldBe(weeks.Select(w => w.WeekStart).OrderBy(d => d));
        for (var i = 1; i < weeks.Count; i++)
        {
            weeks[i].WeekStart.ShouldBe(weeks[i - 1].WeekStart.AddDays(7));
        }

        weeks[^1].WeekStart.ShouldBe(DateOnly.FromDateTime(CurrentMonday()));
    }

    [Fact]
    public async Task Weekly_installs_buckets_on_the_monday_midnight_utc_boundary()
    {
        var monday = CurrentMonday();
        var thisWeek = DateOnly.FromDateTime(monday);
        var lastWeek = thisWeek.AddDays(-7);
        var before = await Weekly();

        Seed(monday);                                  // first instant of this week
        Seed(monday.AddTicks(-1));                     // last instant of last week
        Seed(monday.AddDays(-7));                      // first instant of last week
        Seed(monday.AddDays(-7).AddTicks(-1));         // last instant of the week before

        var after = await Weekly();

        after[thisWeek].ShouldBe(before[thisWeek] + 1);
        after[lastWeek].ShouldBe(before[lastWeek] + 2);
        after[lastWeek.AddDays(-7)].ShouldBe(before[lastWeek.AddDays(-7)] + 1);
    }

    [Fact]
    public async Task Weekly_installs_includes_empty_weeks_as_zero()
    {
        var weeks = await Weekly(52);

        weeks.Count.ShouldBe(52);
        // Nothing in this suite writes an install a year back, so the oldest week is empty.
        weeks[DateOnly.FromDateTime(CurrentMonday()).AddDays(-7 * 51)].ShouldBe(0);
    }

    [Fact]
    public async Task Weekly_installs_counts_only_installed_rows_inside_the_range()
    {
        var monday = CurrentMonday();
        var thisWeek = DateOnly.FromDateTime(monday);
        var before12 = await Weekly(12);
        var before13 = await Weekly(13);

        Seed(monday.AddHours(1), installed: false);
        Seed(null, installed: false);
        Seed(monday.AddDays(-7 * 12).AddHours(1));     // twelve weeks back: outside 12, inside 13

        var after12 = await Weekly(12);
        var after13 = await Weekly(13);

        after12[thisWeek].ShouldBe(before12[thisWeek]);
        after12.Values.Sum().ShouldBe(before12.Values.Sum());
        after13.Values.Sum().ShouldBe(before13.Values.Sum() + 1);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-4, 1)]
    [InlineData(1, 1)]
    [InlineData(52, 52)]
    [InlineData(500, 52)]
    public async Task Weekly_installs_clamps_weeks_to_1_through_52(int requested, int expected)
    {
        var weeks = Body<IEnumerable<PwaInstallWeek>>(await Controller().WeeklyInstalls(requested));

        weeks.Count().ShouldBe(expected);
    }

    [Fact]
    public async Task Readiness_returns_the_checks_rather_than_an_empty_body()
    {
        var readiness = Body<PwaReadiness>(await Controller().Readiness(default));

        readiness.Checks.ShouldNotBeEmpty();
        readiness.Checks.ShouldContain(c => c.Name == "Served over HTTPS");
        readiness.Checks.ShouldContain(c => c.Name == "Start URL has content");
    }

    [Fact]
    public async Task Every_action_returns_a_body_the_dashboard_can_read()
    {
        // Cheap guard against an action being changed to return NoContent, a bare Ok(), or a
        // different envelope. The dashboard reads all three and shows nothing if any is empty.
        var controller = Controller();

        foreach (var result in new[]
        {
            await controller.Summary(default),
            await controller.Installs(),
            await controller.WeeklyInstalls(),
            await controller.Readiness(default),
        })
        {
            var ok = result.ShouldBeOfType<OkObjectResult>();
            ok.Value.ShouldNotBeNull();
        }
    }
}
