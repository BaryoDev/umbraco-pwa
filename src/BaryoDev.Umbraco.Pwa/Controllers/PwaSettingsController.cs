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
    private readonly IPwaOfflinePageResolver? _offlinePages;

    // Resolved from the provider because the store and validator are internal, and a public
    // controller cannot take internal types in its constructor.
    public PwaSettingsController(IServiceProvider services)
    {
        _store = services.GetRequiredService<IPwaSettingsStore>();
        _validator = services.GetRequiredService<PwaSettingsValidator>();
        _options = services.GetRequiredService<IOptionsMonitor<PwaOptions>>();
        _offlinePages = services.GetService<IPwaOfflinePageResolver>();
        _icons = services.GetService<IPwaIconGenerator>();
        _changeToken = services.GetRequiredService<PwaOptionsChangeTokenSource>();
    }

    private readonly IPwaIconGenerator? _icons;
    private readonly PwaOptionsChangeTokenSource _changeToken;

    /// <summary>The saved fields, the appsettings values and what the manifest uses now.</summary>
    [HttpGet("settings")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaSettingsView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult Get()
    {
        var stored = _store.Read(out var read);
        if (!read) return Unavailable();

        var saved = From(stored.Manifest);

        return Ok(new PwaSettingsView
        {
            Revision = stored.Revision,
            Stored = IsEmpty(saved) ? null : saved,
            Config = From(_validator.Configured()),
            Effective = From(_options.CurrentValue.Manifest),
            OfflinePage = OfflinePageView(stored.OfflinePage?.DocumentKey),
            Icons = IconsView(stored.Icons?.MediaKey),
        });
    }

    private PwaIconsView IconsView(Guid? key)
    {
        if (key is not { } mediaKey) return new PwaIconsView();

        var found = _icons?.Find(mediaKey, _options.CurrentValue.Manifest.BackgroundColor);
        return new PwaIconsView
        {
            MediaKey = mediaKey,
            Name = found?.Name,
            Resolved = found is { Ok: true },
            Files = found is { Ok: true }
                ? found.Files.Select(f => new PwaIconFileView
                {
                    Src = f.Src,
                    Sizes = f.Sizes,
                    Type = f.Type,
                    Purpose = f.Purpose,
                }).ToList()
                : [],
        };
    }

    private PwaOfflinePageView OfflinePageView(Guid? key)
    {
        if (key is not { } documentKey) return new PwaOfflinePageView();

        var page = _offlinePages?.Resolve(documentKey);
        return page is { Resolved: true }
            ? new PwaOfflinePageView { DocumentKey = documentKey, Name = page.Name, Url = page.Url, Resolved = true }
            : new PwaOfflinePageView { DocumentKey = documentKey };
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
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Put(
        [FromBody] PwaSettingsSaveRequest request,
        CancellationToken cancellationToken) =>
        Task.FromResult(Save(request));

    private IActionResult Save(PwaSettingsSaveRequest? request)
    {
        if (request?.Revision is not { } expected)
        {
            return Invalid("revision", "A revision is required. Read the settings and send back the revision you got.");
        }

        if (request.Manifest is not { } manifest)
        {
            return Invalid("manifest", "A manifest object is required. Send an object with every field null to clear them all.");
        }

        var current = _store.Read(out var read);
        if (!read) return Unavailable();

        if (expected != current.Revision)
        {
            return Conflict(new PwaSettingsRevision { Revision = current.Revision });
        }

        var candidate = new PwaStoredManifest
        {
            Name = Clean(manifest.Name),
            ShortName = Clean(manifest.ShortName),
            Description = Clean(manifest.Description),
            ThemeColor = Clean(manifest.ThemeColor),
            BackgroundColor = Clean(manifest.BackgroundColor),
            Display = Clean(manifest.Display),
            StartUrl = Clean(manifest.StartUrl),
            Orientation = Clean(manifest.Orientation),
        };

        // Left out keeps what is stored, which is what a client that only knows the manifest expects.
        // A given key is checked again now. A stored one is not, since a save of other fields did
        // not break it.
        var offlinePage = request.OfflinePage is { } requested
            ? (requested.DocumentKey is { } key ? new PwaStoredOfflinePage { DocumentKey = key } : null)
            : current.OfflinePage;

        var icons = request.Icons is { } requestedIcons
            ? (requestedIcons.MediaKey is { } mediaKey ? new PwaStoredIcons { MediaKey = mediaKey } : null)
            : current.Icons;

        var validation = _validator.Validate(candidate);
        var errors = new List<PwaSettingsError>(validation.Errors);
        if (request.OfflinePage is { } checkedPage
            && _validator.OfflinePageError(checkedPage.DocumentKey) is { } offlineError)
        {
            errors.Add(offlineError);
        }

        // Order: the image is only inspected here, so a bad one is still a 400 and nothing is stored.
        // The files are made after the save has gone through, so a refused save (a conflict) leaves
        // no new files behind. If making them then fails, the key just stored is cleared again.
        var colour = candidate.BackgroundColor ?? _validator.Configured().BackgroundColor;
        if (errors.Count == 0
            && request.Icons is { } checkedIcons
            && _validator.IconsError(checkedIcons.MediaKey, colour) is { } iconsError)
        {
            errors.Add(iconsError);
        }

        if (errors.Count > 0)
        {
            return BadRequest(new PwaSettingsErrors { Errors = errors });
        }

        var saved = _store.TrySave(
            new PwaStoredSettings { Manifest = candidate, OfflinePage = offlinePage, Icons = icons },
            expected);
        if (saved.Conflict)
        {
            return Conflict(new PwaSettingsRevision { Revision = saved.Revision });
        }

        if (request.Icons is { } chosen)
        {
            if (chosen.MediaKey is not { } chosenKey)
            {
                _icons?.RemoveAll();
            }
            else
            {
                var made = _icons?.Generate(chosenKey, colour);
                if (made is not { Ok: true })
                {
                    _store.TrySave(
                        new PwaStoredSettings { Manifest = candidate, OfflinePage = offlinePage, Icons = null },
                        saved.Revision);
                    return BadRequest(new PwaSettingsErrors
                    {
                        Errors = [PwaSettingsValidator.IconsProblem(made?.Problem)],
                    });
                }

                _changeToken.Fire();
            }
        }

        return Ok(new PwaSettingsSaveResult { Revision = saved.Revision, Warnings = validation.Warnings });
    }

    /// <summary>Clears every saved field, so the manifest is the one appsettings produce.</summary>
    [HttpDelete("settings")]
    [MapToApiVersion("1.0")]
    [ProducesResponseType(typeof(PwaSettingsRevision), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult Delete()
    {
        _store.Read(out var readable);
        if (!readable) return Unavailable();

        _store.Reset();
        _icons?.RemoveAll();

        var after = _store.Read(out var read);
        if (!read) return Unavailable();

        return Ok(new PwaSettingsRevision { Revision = after.Revision });
    }

    private IActionResult Unavailable() =>
        StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = "Settings unavailable",
            Detail = "The saved settings could not be read just now. Try again in a moment.",
        });

    private IActionResult Invalid(string field, string message) =>
        BadRequest(new PwaSettingsErrors
        {
            Errors = [new PwaSettingsError { Field = field, Message = message }],
        });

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
