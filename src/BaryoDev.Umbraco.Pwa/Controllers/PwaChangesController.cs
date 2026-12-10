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
/// <c>MaxPages * 3</c> rows are read per request. The response carries no publish times.
/// </remarks>
[ApiController]
[AllowAnonymous]
[Route("umbraco/pwa/api")]
public class PwaChangesController : ControllerBase
{
    private const int MaxLookBackDays = 30;
    private const int MaxPagesCeiling = 50;

    // Candidate rows read per request are MaxPages times this, however many pass the checks.
    // Bounds the work an anonymous caller can cause when the newest publishes are not listable.
    private const int CandidateFactor = 3;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IOptionsMonitor<PwaOptions> _options;
    private readonly IOptionsMonitor<RequestHandlerSettings> _requestHandler;
    private readonly IScopeProvider _scopeProvider;
    private readonly IEntityService _entities;
    private readonly IPublicAccessService _publicAccess;
    private readonly IDocumentUrlService _documentUrls;
    private readonly ILanguageService _languages;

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
    }

    [HttpGet("changes")]
    [ServiceFilter(typeof(PwaChangesRateLimitFilter))]
    [ProducesResponseType(200)]
    public async Task<IActionResult> Changes(string? since)
    {
        var sync = _options.CurrentValue.ServiceWorker.ContentSync;
        if (!sync.Enabled) return NotFound();

        // Taken before the query, so a publish landing while it runs is reported again next time
        // rather than missed.
        var mark = DateTime.UtcNow;
        Response.Headers.CacheControl = "no-store";

        var urls = new List<string>();
        var truncated = false;

        if (TryReadSince(since, mark, out var floor))
        {
            var max = Math.Clamp(sync.MaxPages, 1, MaxPagesCeiling);
            var limit = max * CandidateFactor;
            var candidates = Candidates(floor, limit);

            if (candidates.Count > 0)
            {
                // Variant pages are listed under the default culture only.
                var culture = await _languages.GetDefaultIsoCodeAsync();
                var skip = SkipPrefixes();

                foreach (var key in candidates)
                {
                    // A further row once the cap is full means there may be more.
                    if (urls.Count == max)
                    {
                        truncated = true;
                        break;
                    }

                    var url = Listable(key, culture, skip);
                    if (url is not null) urls.Add(url);
                }

                if (candidates.Count == limit) truncated = true;
            }
        }

        var body = JsonSerializer.Serialize(
            new { mark = mark.ToString("O", CultureInfo.InvariantCulture), urls, truncated },
            Json);

        return Content(body, "application/json");
    }

    // A missing, unparseable or future mark means the caller has none. Older than the look-back
    // window is pulled forward to it.
    private static bool TryReadSince(string? since, DateTime now, out DateTime floor)
    {
        floor = default;

        if (string.IsNullOrWhiteSpace(since)
            || !DateTime.TryParse(
                since,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
            || parsed > now)
        {
            return false;
        }

        var earliest = now.AddDays(-MaxLookBackDays);
        floor = parsed < earliest ? earliest : parsed;
        return true;
    }

    private List<Guid> Candidates(DateTime floor, int limit)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);

        var sql = scope.SqlContext.Sql()
            .Select<PwaContentChangeDto>()
            .From<PwaContentChangeDto>()
            .Where<PwaContentChangeDto>(x => x.PublishedAt > floor)
            .OrderByDescending<PwaContentChangeDto>(x => x.PublishedAt);

        return scope.Database.SkipTake<PwaContentChangeDto>(0, limit, sql)
            .Select(r => r.NodeKey)
            .ToList();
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
