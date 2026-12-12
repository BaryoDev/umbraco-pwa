using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// Issues submission tokens and takes in form submissions replayed from a visitor's device.
/// Anonymous, off by default, and answers 404 until <see cref="PwaFormSyncOptions.Enabled"/> is set.
/// </summary>
/// <remarks>
/// No antiforgery: a replayed submission has no page to carry an antiforgery token, and the token
/// issued here is the bound instead. It is weaker, because anyone can fetch one, and
/// THREAT-MODEL.md says so. Submitted values and the key are never logged or stored.
/// </remarks>
[ApiController]
[AllowAnonymous]
[Route("umbraco/pwa/api/forms-sync")]
public class PwaFormSyncController : ControllerBase
{
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxFields = 100;
    private const int MaxFieldNameLength = 200;
    private const int MaxValueLength = 20_000;
    private const int MaxValuesPerField = 50;
    private const int MaxReasonLength = 300;
    private const int MaxFormIdLength = 200;

    private static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IOptionsMonitor<PwaOptions> _options;
    private readonly PwaFormSyncTokens _tokens;
    private readonly IPwaSyncKeyStore _keys;
    private readonly IServiceProvider _services;
    private readonly ILogger<PwaFormSyncController> _logger;

    // Resolved from the provider so the public constructor does not change when a dependency does.
    public PwaFormSyncController(IServiceProvider services)
    {
        _services = services;
        _options = services.GetRequiredService<IOptionsMonitor<PwaOptions>>();
        _tokens = services.GetRequiredService<PwaFormSyncTokens>();
        _keys = services.GetRequiredService<IPwaSyncKeyStore>();
        _logger = services.GetRequiredService<ILogger<PwaFormSyncController>>();
    }

    [HttpGet("token")]
    [ServiceFilter(typeof(PwaFormSyncRateLimitFilter))]
    [ProducesResponseType(200)]
    public IActionResult Token(string? form)
    {
        var sync = _options.CurrentValue.FormSync;
        if (!sync.Enabled || !IsListed(sync, form)) return NotFound();

        Response.Headers.CacheControl = "no-store";

        var issued = _tokens.Issue(form!, PwaFormSyncLimits.TokenLifetime(sync));
        return Answer(StatusCodes.Status200OK, new
        {
            token = issued.Token,
            key = issued.Key,
            expiresAt = issued.ExpiresAt.UtcDateTime,
        });
    }

    [HttpPost]
    [ServiceFilter(typeof(PwaFormSyncRateLimitFilter))]
    [ProducesResponseType(200)]
    public async Task<IActionResult> Submit(CancellationToken cancellationToken)
    {
        var sync = _options.CurrentValue.FormSync;
        if (!sync.Enabled) return NotFound();

        Response.Headers.CacheControl = "no-store";

        if (!IsSameOrigin()) return StatusCode(StatusCodes.Status403Forbidden);

        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType)
            || !(string.Equals(contentType.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase)
                || (contentType.MediaType.Value?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) ?? false)))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        var body = await ReadBoundedAsync(cancellationToken);
        if (body is null || !TryParse(body, out var token, out var values)) return BadRequest();

        if (!_tokens.TryRead(token, out var formId, out var key, out var tokenExpiry))
        {
            return Answer(StatusCodes.Status400BadRequest, new { status = "expired" });
        }

        if (!IsListed(sync, formId)) return NotFound();

        var handler = _services.GetService<IPwaFormSubmissionHandler>();
        if (handler is null) return Answer(StatusCodes.Status501NotImplemented, new { status = "no-handler" });

        // The row has to outlive the token, or a token still in date could be replayed once the
        // row is swept.
        var expires = DateTime.UtcNow + PwaFormSyncLimits.MaxAge(sync);
        if (tokenExpiry.UtcDateTime > expires) expires = tokenExpiry.UtcDateTime;

        var hash = PwaFormSyncTokens.Hash(key);
        if (!_keys.TryClaim(hash, expires)) return Answer(StatusCodes.Status200OK, new { status = "duplicate" });

        PwaFormSubmissionResult? result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HandlerTimeout);
            result = await handler.SubmitAsync(new PwaFormSubmission(formId, values), timeout.Token);
        }
        catch (Exception ex)
        {
            // The type only. A handler's message can carry what the visitor typed.
            _keys.Release(hash);
            _logger.LogWarning("A forms sync handler failed for form {FormId}: {ExceptionType}.", formId, ex.GetType().Name);
            return Answer(StatusCodes.Status502BadGateway, new { status = "failed" });
        }

        if (result is null)
        {
            _keys.Release(hash);
            _logger.LogWarning("A forms sync handler returned no result for form {FormId}.", formId);
            return Answer(StatusCodes.Status502BadGateway, new { status = "failed" });
        }

        if (result.IsAccepted) return Answer(StatusCodes.Status200OK, new { status = "accepted" });

        _keys.Release(hash);

        if (result.IsInvalid)
        {
            return Answer(StatusCodes.Status422UnprocessableEntity, new { status = "invalid", errors = result.Errors });
        }

        var reason = result.Reason ?? string.Empty;
        if (reason.Length > MaxReasonLength) reason = reason[..MaxReasonLength];
        return Answer(StatusCodes.Status422UnprocessableEntity, new { status = "rejected", reason });
    }

    private IActionResult Answer(int status, object body) =>
        new ContentResult
        {
            StatusCode = status,
            ContentType = "application/json",
            Content = JsonSerializer.Serialize(body, Json),
        };

    private static bool IsListed(PwaFormSyncOptions sync, string? formId) =>
        !string.IsNullOrEmpty(formId)
        && formId.Length <= MaxFormIdLength
        && sync.FormIds.Contains(formId, StringComparer.Ordinal);

    // A browser sends Origin on every POST and Sec-Fetch-Site on current ones. A request with
    // neither did not come from a page.
    private bool IsSameOrigin()
    {
        if (Request.Headers.TryGetValue(HeaderNames.Origin, out var origin))
        {
            var expected = $"{Request.Scheme}://{Request.Host}";
            return origin.Count == 1 && string.Equals(origin[0], expected, StringComparison.OrdinalIgnoreCase);
        }

        return Request.Headers.TryGetValue("Sec-Fetch-Site", out var site)
            && site.Count == 1
            && string.Equals(site[0], "same-origin", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<byte[]?> ReadBoundedAsync(CancellationToken cancellationToken)
    {
        if (Request.ContentLength > MaxBodyBytes) return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes) return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static bool TryParse(byte[] body, out string token, out Dictionary<string, string[]> values)
    {
        token = string.Empty;
        values = new Dictionary<string, string[]>(StringComparer.Ordinal);

        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (!root.TryGetProperty("token", out var tokenElement)
                || tokenElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            token = tokenElement.GetString() ?? string.Empty;

            if (!root.TryGetProperty("values", out var valuesElement)
                || valuesElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var field in valuesElement.EnumerateObject())
            {
                if (values.Count >= MaxFields
                    || field.Name.Length > MaxFieldNameLength
                    || values.ContainsKey(field.Name))
                {
                    return false;
                }

                var list = new List<string>();
                if (field.Value.ValueKind == JsonValueKind.String)
                {
                    list.Add(field.Value.GetString()!);
                }
                else if (field.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in field.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || list.Count >= MaxValuesPerField) return false;
                        list.Add(item.GetString()!);
                    }
                }
                else
                {
                    return false;
                }

                if (list.Any(v => v.Length > MaxValueLength)) return false;
                values[field.Name] = list.ToArray();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
