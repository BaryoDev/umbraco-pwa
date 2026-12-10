using Asp.Versioning;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Api.Management.Controllers;
using Umbraco.Cms.Api.Management.Routing;
using Umbraco.Cms.Web.Common.Authorization;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// Backoffice-only read and write of the manifest fields an editor can change without a deploy.
/// Nothing here touches visitor data, and nothing leaves the server.
/// </summary>
[ApiVersion("1.0")]
[VersionedApiBackOfficeRoute("baryodev/pwa")]
[ApiExplorerSettings(GroupName = "PWA")]
[Authorize(Policy = AuthorizationPolicies.SectionAccessSettings)]
public class PwaSettingsController : ManagementApiControllerBase
{
    private readonly IPwaSettingsStore _store;
    private readonly PwaSettingsValidator _validator;
    private readonly IOptionsMonitor<PwaOptions> _options;

    // Resolved from the provider because the store and validator are internal, and a public
    // controller cannot take internal types in its constructor.
    public PwaSettingsController(IServiceProvider services)
    {
        _store = services.GetRequiredService<IPwaSettingsStore>();
        _validator = services.GetRequiredService<PwaSettingsValidator>();
        _options = services.GetRequiredService<IOptionsMonitor<PwaOptions>>();
    }

    /// <summary>The saved fields, the appsettings values and what the manifest uses now.</summary>
    [HttpGet("settings")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaSettingsView), StatusCodes.Status200OK)]
    public IActionResult Get()
    {
        var stored = _store.Read();
        var saved = From(stored.Manifest);

        return Ok(new PwaSettingsView
        {
            Revision = stored.Revision,
            Stored = IsEmpty(saved) ? null : saved,
            Config = From(_validator.Configured().Manifest),
            Effective = From(_options.CurrentValue.Manifest),
        });
    }

    /// <summary>
    /// Saves the manifest fields. A null or blank field goes back to appsettings. A stale revision
    /// is a 409 carrying the current one, and any error writes nothing.
    /// </summary>
    [HttpPut("settings")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaSettingsSaveResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PwaSettingsErrors), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(PwaSettingsRevision), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Put(
        [FromBody] PwaSettingsSaveRequest request,
        CancellationToken cancellationToken)
    {
        var current = _store.Read().Revision;
        if (request is null || request.Revision != current)
        {
            return Conflict(new PwaSettingsRevision { Revision = current });
        }

        var candidate = new PwaStoredManifest
        {
            Name = Clean(request.Manifest?.Name),
            ShortName = Clean(request.Manifest?.ShortName),
            Description = Clean(request.Manifest?.Description),
            ThemeColor = Clean(request.Manifest?.ThemeColor),
            BackgroundColor = Clean(request.Manifest?.BackgroundColor),
            Display = Clean(request.Manifest?.Display),
            StartUrl = Clean(request.Manifest?.StartUrl),
            Orientation = Clean(request.Manifest?.Orientation),
        };

        var validation = await _validator.ValidateAsync(Request, candidate, cancellationToken);
        if (validation.Errors.Count > 0)
        {
            return BadRequest(new PwaSettingsErrors { Errors = validation.Errors });
        }

        var saved = _store.TrySave(new PwaStoredSettings { Manifest = candidate }, request.Revision);
        if (saved.Conflict)
        {
            return Conflict(new PwaSettingsRevision { Revision = saved.Revision });
        }

        return Ok(new PwaSettingsSaveResult { Revision = saved.Revision, Warnings = validation.Warnings });
    }

    /// <summary>Clears every saved field, so the manifest is the one appsettings produce.</summary>
    [HttpDelete("settings")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaSettingsRevision), StatusCodes.Status200OK)]
    public IActionResult Delete()
    {
        _store.Reset();
        return Ok(new PwaSettingsRevision { Revision = _store.Read().Revision });
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static PwaManifestSettings From(PwaStoredManifest m) => new()
    {
        Name = Clean(m.Name),
        ShortName = Clean(m.ShortName),
        Description = Clean(m.Description),
        ThemeColor = Clean(m.ThemeColor),
        BackgroundColor = Clean(m.BackgroundColor),
        Display = Clean(m.Display),
        StartUrl = Clean(m.StartUrl),
        Orientation = Clean(m.Orientation),
    };

    private static PwaManifestSettings From(PwaManifestOptions m) => new()
    {
        Name = m.Name,
        ShortName = m.ShortName,
        Description = m.Description,
        ThemeColor = m.ThemeColor,
        BackgroundColor = m.BackgroundColor,
        Display = m.Display,
        StartUrl = m.StartUrl,
        Orientation = m.Orientation,
    };

    private static bool IsEmpty(PwaManifestSettings s) =>
        s.Name is null && s.ShortName is null && s.Description is null && s.ThemeColor is null
        && s.BackgroundColor is null && s.Display is null && s.StartUrl is null && s.Orientation is null;
}
