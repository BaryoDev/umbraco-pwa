using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;using Umbraco.Cms.Api.Management.Controllers;
using Umbraco.Cms.Api.Management.Routing;
using Umbraco.Cms.Web.Common.Authorization;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// Backoffice-only read side, feeding the dashboard. This is the reason the package exists:
/// the adoption numbers live in the same backoffice as everything else, rather than behind a
/// separate login on a third-party service.
/// </summary>
[ApiVersion("1.0")]
[VersionedApiBackOfficeRoute("baryodev/pwa")]
// No [MapToApi]: ManagementApiControllerBase already maps to the "management"
// document, so these endpoints show up alongside Umbraco's own without this package
// having to own an OpenAPI document that moves between majors.
[ApiExplorerSettings(GroupName = "PWA")]
[Authorize(Policy = AuthorizationPolicies.SectionAccessSettings)]
public class PwaInstallsController : ManagementApiControllerBase
{
    private readonly IPwaInstallService _installs;
    private readonly IPwaReadinessService _readiness;

    public PwaInstallsController(IPwaInstallService installs, IPwaReadinessService readiness)
    {
        _installs = installs;
        _readiness = readiness;
    }

    [HttpGet("summary")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaInstallSummary), StatusCodes.Status200OK)]
    public async Task<IActionResult> Summary(CancellationToken cancellationToken)
        => Ok(await _installs.GetSummaryAsync(cancellationToken));

    /// <summary>Installed devices grouped by service worker version, most devices first.</summary>
    [HttpGet("installs/shells")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(IEnumerable<PwaShellShare>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Shells(CancellationToken cancellationToken)
        => Ok(await _installs.GetShellSpreadAsync(cancellationToken));

    /// <summary>Install funnel totals. Chromium only: devices without beforeinstallprompt are left out.</summary>
    [HttpGet("installs/funnel")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaInstallFunnel), StatusCodes.Status200OK)]
    public async Task<IActionResult> Funnel(CancellationToken cancellationToken)
        => Ok(await _installs.GetInstallFunnelAsync(cancellationToken));

    /// <summary>Day 7 and day 30 retention of installs made while TrackActiveDays was on.</summary>
    [HttpGet("installs/retention")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaRetention), StatusCodes.Status200OK)]
    public async Task<IActionResult> Retention(CancellationToken cancellationToken)
        => Ok(await _installs.GetRetentionAsync(cancellationToken));

    /// <summary>
    /// Offline launches and cache-served requests for one month, yyyy-MM in UTC, default the current
    /// month. A month that is not in that form is a 400.
    /// </summary>
    [HttpGet("installs/offline")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaOfflineUse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Offline(
        [FromQuery] string? month = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(month)) month = null;
        else if (PwaOfflineMonth.Valid(month) is null) return BadRequest("month must be yyyy-MM.");
        return Ok(await _installs.GetOfflineUseAsync(month, cancellationToken));
    }

    /// <summary>Installs per week, oldest first, including empty weeks. Weeks is clamped to 1..52.</summary>
    [HttpGet("installs/weekly")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(IEnumerable<PwaInstallWeek>), StatusCodes.Status200OK)]
    public async Task<IActionResult> WeeklyInstalls(
        [FromQuery] int weeks = 12,
        CancellationToken cancellationToken = default)
        => Ok(await _installs.GetWeeklyInstallsAsync(Math.Clamp(weeks, 1, 52), cancellationToken));

    /// <summary>
    /// Why the site is or is not installable. Browsers enforce these conditions silently, so
    /// without this the only symptom of a broken setup is an install prompt that never appears.
    /// </summary>
    [HttpGet("readiness")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaReadiness), StatusCodes.Status200OK)]
    public async Task<IActionResult> Readiness(CancellationToken cancellationToken)
        => Ok(await _readiness.CheckAsync(Request, cancellationToken));

    [HttpGet("installs")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(IEnumerable<PwaInstallModel>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Installs(
        [FromQuery] bool installedOnly = false,
        CancellationToken cancellationToken = default)
        => Ok(await _installs.GetAllAsync(installedOnly, cancellationToken));

    /// <summary>Paged form of <c>installs</c>. Take is clamped to 1..500; a negative skip is a 400.</summary>
    [HttpGet("installs/page")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaInstallPage), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> InstallsPage(
        [FromQuery] int skip = 0,
        [FromQuery] int take = 50,
        [FromQuery] bool installedOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (skip < 0) return BadRequest("skip must not be negative.");
        take = Math.Clamp(take, 1, 500);
        return Ok(await _installs.GetPageAsync(skip, take, installedOnly, cancellationToken));
    }
}
