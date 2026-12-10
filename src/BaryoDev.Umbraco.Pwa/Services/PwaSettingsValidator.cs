using BaryoDev.Umbraco.Pwa.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace BaryoDev.Umbraco.Pwa.Services;

internal sealed record PwaSettingsValidation(List<PwaSettingsError> Errors, List<string> Warnings);

/// <summary>
/// Decides whether a set of manifest fields may be saved. Errors block the save. Warnings do not.
/// </summary>
internal sealed class PwaSettingsValidator
{
    private readonly IOptionsMonitor<PwaOptions> _current;
    private readonly IConfiguration _configuration;
    private readonly PwaReadinessService _readiness;

    public PwaSettingsValidator(
        IOptionsMonitor<PwaOptions> current,
        IConfiguration configuration,
        PwaReadinessService readiness)
    {
        _current = current;
        _configuration = configuration;
        _readiness = readiness;
    }

    /// <summary>The options appsettings alone produce, without the stored overlay.</summary>
    public PwaOptions Configured() =>
        _configuration.GetSection(PwaOptions.SectionName).Get<PwaOptions>() ?? new PwaOptions();

    public async Task<PwaSettingsValidation> ValidateAsync(
        HttpRequest request,
        PwaStoredManifest candidate,
        CancellationToken ct)
    {
        var errors = FieldErrors(candidate);
        var warnings = new List<string>();
        if (errors.Count > 0) return new PwaSettingsValidation(errors, warnings);

        var next = Configured();
        PwaSettingsOverlay.Apply(next.Manifest, candidate);

        var before = await _readiness.CheckAsync(request, _current.CurrentValue, ct);
        var after = await _readiness.CheckAsync(request, next, ct);

        foreach (var check in after.Checks.Where(c => !c.Passed))
        {
            var passedBefore = before.Checks.Any(b => b.Name == check.Name && b.Passed);
            if (!check.Advisory && passedBefore)
            {
                errors.Add(new PwaSettingsError
                {
                    Field = FieldFor(check.Name),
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

    private static string FieldFor(string checkName) => checkName switch
    {
        "Manifest has a name" => "name",
        "Display mode is app-like" => "display",
        "Start URL has content" => "startUrl",
        _ => checkName,
    };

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
