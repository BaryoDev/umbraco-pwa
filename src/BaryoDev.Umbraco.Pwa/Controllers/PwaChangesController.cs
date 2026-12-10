using System.Globalization;
using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Persistence;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Scoping;
using Umbraco.Extensions;

namespace BaryoDev.Umbraco.Pwa.Controllers;

/// <summary>
/// Answers which public pages were published since the caller last asked. Anonymous, off by
/// default, and answers 404 until <see cref="PwaContentSyncOptions.Enabled"/> is set.
/// </summary>
/// <remarks>
/// The table the publish handler keeps is only a list of candidates: a node key and a time. Every
/// rule is checked against the live node at request time, so a stale row can never list a page
/// that is trashed, moved under a protected parent or without a URL. At most
/// <c>MaxPages * 3</c> rows are read per request, oldest first, so a caller that resumes from the
/// returned mark reaches every row. Only rows older than the settle window are read. The response
/// carries no publish times.
/// </remarks>
[ApiController]
[AllowAnonymous]
[Route("umbraco/pwa/api")]
public class PwaChangesController : ControllerBase
{
    private const int MaxLookBackDays = 30;
    private const int MaxPagesCeiling = 50;

    // Candidate rows read per request are MaxPages times this, however many pass the checks.
    // Bounds the work an anonymous caller can cause when the rows are not listable.
    private const int CandidateFactor = 3;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IOptionsMonitor<PwaOptions> _options;
    private readonly IOptionsMonitor<RequestHandlerSettings> _requestHandler;
    private readonly IScopeProvider _scopeProvider;
    private readonly IEntityService _entities;
    private readonly IPublicAccessService _publicAccess;
    private readonly IDocumentUrlService _documentUrls;
    private readonly ILanguageService _languages;
    private readonly PwaChangesSettle _settle;

    // Resolved from the provider so the public constructor does not change when a dependency does.
    public PwaChangesController(IServiceProvider services)
    {
        _options = services.GetRequiredService<IOptionsMonitor<PwaOptions>>();
        _requestHandler = services.GetRequiredService<IOptionsMonitor<RequestHandlerSettings>>();
        _scopeProvider = services.GetRequiredService<IScopeProvider>();
        _entities = services.GetRequiredService<IEntityService>();
        _publicAccess = services.GetRequiredService<IPublicAccessService>();
        _documentUrls = services.GetRequiredService<IDocumentUrlService>();
        _languages = services.GetRequiredService<ILanguageService>();
        _settle = services.GetRequiredService<PwaChangesSettle>();
    }

    [HttpGet("changes")]
    [ServiceFilter(typeof(PwaChangesRateLimitFilter))]
    [ProducesResponseType(200)]
    public async Task<IActionResult> Changes(string? since)
    {
        var sync = _options.CurrentValue.ServiceWorker.ContentSync;
        if (!sync.Enabled) return NotFound();

        var now = DateTime.UtcNow;
        Response.Headers.CacheControl = "no-store";

        var urls = new List<string>();
        var truncated = false;

        // A row is not eligible until it has settled: its publish has committed and the URL cache
        // has caught up. Newer rows are returned by a later call.
        var cutoff = now - _settle.Window;
        var mark = new Cursor(cutoff, int.MaxValue);

        if (TryReadSince(since, now, out var floor))
        {
            var max = Math.Clamp(sync.MaxPages, 1, MaxPagesCeiling);
            var limit = max * CandidateFactor;

            // One row more than the limit is fetched only to learn whether rows remain unread.
            var rows = Candidates(floor, cutoff, limit + 1);
            var read = Math.Min(rows.Count, limit);
            var consumed = 0;

            if (read > 0)
            {
                // Variant pages are listed under the default culture only.
                var culture = await _languages.GetDefaultIsoCodeAsync();
                var skip = SkipPrefixes();

                while (consumed < read && urls.Count < max)
                {
                    var url = Listable(rows[consumed].NodeKey, culture, skip);
                    if (url is not null) urls.Add(url);
                    consumed++;
                }
            }

            truncated = consumed < rows.Count;
            if (truncated) mark = new Cursor(rows[consumed - 1].PublishedAt, rows[consumed - 1].Id);

            // Never earlier than the caller's own mark.
            if (mark.At < floor.At) mark = floor;
        }

        var body = JsonSerializer.Serialize(
            new
            {
                mark = Format(mark),
                urls,
                truncated,
            },
            Json);

        return Content(body, "application/json");
    }

    // The mark: a (publishedAt, row id) cursor. Without an id it means after every row at that time.
    private readonly record struct Cursor(DateTime At, int Id);

    private static string Format(Cursor c)
    {
        var time = DateTime.SpecifyKind(c.At, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
        return c.Id == int.MaxValue ? time : time + "~" + c.Id.ToString(CultureInfo.InvariantCulture);
    }

    // A missing, unparseable or future mark means the caller has none, and so does a bad id. Older
    // than the look-back window is pulled forward to it.
    private static bool TryReadSince(string? since, DateTime now, out Cursor floor)
    {
        floor = default;

        if (string.IsNullOrWhiteSpace(since)) return false;

        var timePart = since;
        var id = int.MaxValue;
        var tilde = since.IndexOf('~');
        if (tilde >= 0)
        {
            timePart = since[..tilde];
            if (!long.TryParse(since[(tilde + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                || n < 1)
            {
                return false;
            }

            id = (int)Math.Min(n, int.MaxValue);
        }

        if (!DateTime.TryParse(
                timePart,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
            || parsed > now)
        {
            return false;
        }

        var earliest = now.AddDays(-MaxLookBackDays);
        floor = parsed < earliest ? new Cursor(earliest, int.MaxValue) : new Cursor(parsed, id);
        return true;
    }

    private List<PwaContentChangeDto> Candidates(Cursor floor, DateTime cutoff, int limit)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);

        var at = floor.At;
        var after = floor.Id;

        var sql = scope.SqlContext.Sql()
            .Select<PwaContentChangeDto>()
            .From<PwaContentChangeDto>()
            .Where<PwaContentChangeDto>(x => x.PublishedAt <= cutoff
                && (x.PublishedAt > at || (x.PublishedAt == at && x.Id > after)))
            .OrderBy<PwaContentChangeDto>(x => x.PublishedAt)
            .OrderBy<PwaContentChangeDto>(x => x.Id);

        return scope.Database.SkipTake<PwaContentChangeDto>(0, limit, sql);
    }

    private string[] SkipPrefixes()
    {
        var pathBase = Request.PathBase.Value ?? string.Empty;
        var skip = _options.CurrentValue.ServiceWorker.SkipPaths;

        // The backoffice is always excluded, whatever SkipPaths says. The report endpoint lives
        // under it.
        return PwaPathRules.SkipPrefixes(skip.Append("/umbraco/"), pathBase);
    }

    /// <summary>The path an anonymous visitor can open for this node, or null when there is none.</summary>
    private string? Listable(Guid key, string? culture, string[] skip)
    {
        var entity = _entities.Get(key, UmbracoObjectTypes.Document);
        if (entity is null || entity.Trashed) return null;

        // The live content path (-1,1055,1060), not a URL: a URL yields no node ids and the lookup
        // silently never matches. IsProtected also covers a protected ancestor.
        if (_publicAccess.IsProtected(entity.Path).Success) return null;

        var route = _documentUrls.GetLegacyRouteFormat(key, culture, false);

        // "#" is no URL. A route that does not start with a slash is prefixed with the id of a
        // node that has a domain assigned, which this endpoint does not list.
        if (string.IsNullOrEmpty(route) || !route.StartsWith('/') || route.StartsWith("//", StringComparison.Ordinal)) return null;

        // The route has to lead back to this node, or the visitor would land somewhere else.
        if (_documentUrls.GetDocumentKeyByRoute(route, culture, null, false) != key) return null;

        var path = route;
        if (_requestHandler.CurrentValue.AddTrailingSlash && !path.EndsWith('/')) path += "/";

        var url = (Request.PathBase.Value ?? string.Empty).TrimEnd('/') + path;

        return PwaPathRules.IsSkipped(url, skip) ? null : url;
    }
}
