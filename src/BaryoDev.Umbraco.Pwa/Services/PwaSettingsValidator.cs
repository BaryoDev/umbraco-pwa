using BaryoDev.Umbraco.Pwa.Models;
using Microsoft.Extensions.Options;

namespace BaryoDev.Umbraco.Pwa.Services;

internal sealed record PwaSettingsValidation(List<PwaSettingsError> Errors, List<string> Warnings);

/// <summary>
/// Decides whether a set of manifest fields may be saved. Errors block the save. Warnings do not.
/// </summary>
internal sealed class PwaSettingsValidator
{
    private readonly IOptionsMonitor<PwaOptions> _current;
    private readonly PwaConfiguredManifest _configured;
    private readonly PwaReadinessService _readiness;
    private readonly IPwaOfflinePageResolver? _offlinePages;

    public PwaSettingsValidator(
        IOptionsMonitor<PwaOptions> current,
        PwaConfiguredManifest configured,
        PwaReadinessService readiness,
        IPwaOfflinePageResolver? offlinePages = null,
        IPwaIconGenerator? icons = null)
    {
        _current = current;
        _configured = configured;
        _readiness = readiness;
        _offlinePages = offlinePages;
        _icons = icons;
    }

    private readonly IPwaIconGenerator? _icons;

    /// <summary>
    /// The source is checked against the limits here without writing any file, so one that cannot be
    /// used is refused before anything is stored. Null when no key is given or the source is usable.
    /// </summary>
    public PwaSettingsError? IconsError(Guid? key, string? backgroundColour)
    {
        if (key is not { } mediaKey) return null;

        var result = _icons?.Validate(mediaKey);
        if (result is { Ok: true }) return null;

        return IconsProblem(result?.Problem);
    }

    public static PwaSettingsError IconsProblem(string? problem) => new()
    {
        Field = "icons",
        Message = problem ?? "The icons cannot be generated on this site.",
    };

    /// <summary>
    /// The offline page is shown to everyone, so the node must exist, be published, be open to the
    /// public and have a URL on this site. Null when the key is acceptable or none is given.
    /// </summary>
    public PwaSettingsError? OfflinePageError(Guid? key)
    {
        if (key is not { } documentKey) return null;

        var page = _offlinePages?.Resolve(documentKey);
        if (page is { Resolved: true }) return null;

        return new PwaSettingsError
        {
            Field = "offlinePage",
            Message = "The offline page must be a published page that is open to everyone. "
                + (page?.Problem ?? "That page could not be checked just now. Try again in a moment."),
        };
    }

    /// <summary>The manifest fields from every source except the stored overlay.</summary>
    public PwaStoredManifest Configured()
    {
        _ = _current.CurrentValue;
        return _configured.Values;
    }

    /// <summary>
    /// Field rules, then the three readiness checks an editor can change, before and after. Only
    /// those three are compared, and none of them makes an HTTP request.
    /// </summary>
    public PwaSettingsValidation Validate(PwaStoredManifest candidate)
    {
        var errors = FieldErrors(candidate);
        var warnings = new List<string>();
        if (errors.Count > 0) return new PwaSettingsValidation(errors, warnings);

        var before = _readiness.EditableChecks(_current.CurrentValue);

        var next = new PwaOptions();
        _configured.CopyTo(next.Manifest);
        PwaSettingsOverlay.Apply(next.Manifest, candidate);

        var after = _readiness.EditableChecks(next);

        foreach (var (field, check) in after.Where(a => !a.Check.Passed))
        {
            var passedBefore = before.Any(b => b.Field == field && b.Check.Passed);
            if (passedBefore)
            {
                errors.Add(new PwaSettingsError
                {
                    Field = field,
                    Message = $"This change would stop the site being installable. {check.Name}: {check.Detail}",
                });
            }
            else
            {
                warnings.Add($"{check.Name}: {check.Detail}");
            }
        }

        return new PwaSettingsValidation(errors, warnings);
    }

    private static List<PwaSettingsError> FieldErrors(PwaStoredManifest m)
    {
        var errors = new List<PwaSettingsError>();

        Check(errors, PwaManifestField.Name, "name", "Name", m.Name, null);
        Check(errors, PwaManifestField.ShortName, "shortName", "Short name", m.ShortName, null);
        Check(errors, PwaManifestField.Description, "description", "Description", m.Description, null);
        Check(errors, PwaManifestField.ThemeColor, "themeColor", "Theme colour", m.ThemeColor,
            "must be a hex colour such as #1b1721 or #fff");
        Check(errors, PwaManifestField.BackgroundColor, "backgroundColor", "Background colour", m.BackgroundColor,
            "must be a hex colour such as #1b1721 or #fff");
        Check(errors, PwaManifestField.Display, "display", "Display", m.Display,
            "must be one of " + string.Join(", ", PwaInstallService.KnownDisplayModes));
        Check(errors, PwaManifestField.StartUrl, "startUrl", "Start URL", m.StartUrl,
            "must be a path on this site that starts with a single slash, such as /app. "
            + "A full web address is not allowed");
        Check(errors, PwaManifestField.Orientation, "orientation", "Orientation", m.Orientation,
            "must be one of " + string.Join(", ", PwaAssetGenerator.KnownOrientations));

        return errors;
    }

    private static void Check(
        List<PwaSettingsError> errors,
        PwaManifestField field,
        string name,
        string label,
        string? value,
        string? rule)
    {
        if (string.IsNullOrWhiteSpace(value) || PwaSettingsOverlay.IsSane(field, value)) return;

        var message = value.Length > PwaSettingsOverlay.MaxFieldLength
            ? $"{label} must be {PwaSettingsOverlay.MaxFieldLength} characters or fewer."
            : $"{label} {rule ?? "is not valid"}.";

        errors.Add(new PwaSettingsError { Field = name, Message = message });
    }
}
