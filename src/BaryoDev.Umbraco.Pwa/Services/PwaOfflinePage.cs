using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Entities;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// What a chosen offline page is right now. <see cref="PathIds"/> are the ids of the node and its
/// ancestors, so a change above the node can be told apart from one elsewhere.
/// </summary>
internal sealed record PwaOfflinePage(
    bool Resolved,
    string? Name,
    string? Url,
    string? Problem,
    IReadOnlyList<int> PathIds);

internal interface IPwaOfflinePageResolver
{
    /// <summary>Never throws. A page that cannot be used says why in <see cref="PwaOfflinePage.Problem"/>.</summary>
    PwaOfflinePage Resolve(Guid documentKey);
}

/// <summary>
/// The offline page is served to everyone, signed in or not, so it has to exist, be published, be
/// open to the public and have a URL on this site. The same rules run on save and on every options
/// build, because the row can be written by other means and protection can be added later.
/// </summary>
internal sealed class PwaOfflinePageResolver : IPwaOfflinePageResolver
{
    // Only used to ask for a relative URL. No request is needed for it.
    private static readonly Uri LocalSite = new("http://localhost/");

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PwaOfflinePageResolver> _logger;

    // A scope per lookup, so the lifetimes of the Umbraco services used here are not this class's concern.
    public PwaOfflinePageResolver(IServiceScopeFactory scopes, ILogger<PwaOfflinePageResolver> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public PwaOfflinePage Resolve(Guid documentKey)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var services = scope.ServiceProvider;

            var content = services.GetRequiredService<IEntityService>().Get(documentKey, UmbracoObjectTypes.Document);
            if (content is null) return Unusable([], "That page no longer exists.");

            var ids = PathIds(content);
            if (content.Trashed) return Unusable(ids, "That page is in the recycle bin.");

            // The comma path of the node, as PwaPrivateResponseMiddleware explains, not a URL.
            if (services.GetRequiredService<IPublicAccessService>().IsProtected(content.Path).Success)
            {
                return Unusable(ids, "That page is protected, so visitors who are not signed in could not see it.");
            }

            // Published is not read from the node: an unpublished page has no published URL.
            string url;
            using (services.GetRequiredService<IUmbracoContextFactory>().EnsureUmbracoContext())
            {
                url = services.GetRequiredService<IPublishedUrlProvider>()
                    .GetUrl(documentKey, UrlMode.Relative, null, LocalSite);
            }

            if (string.IsNullOrWhiteSpace(url) || url == "#" || !PwaAssetGenerator.IsValidImportScript(url))
            {
                return Unusable(ids, "That page is not published or has no URL on this site.");
            }

            return new PwaOfflinePage(true, content.Name, url, null, ids);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA offline page could not be looked up.");
            return Unusable([], "That page could not be checked just now. Try again in a moment.");
        }
    }

    private static PwaOfflinePage Unusable(IReadOnlyList<int> ids, string problem) =>
        new(false, null, null, problem, ids);

    private static int[] PathIds(IEntitySlim content) =>
        content.Path.Split(',')
            .Select(p => int.TryParse(p, out var id) ? id : (int?)null)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Append(content.Id)
            .Distinct()
            .ToArray();
}

/// <summary>
/// Remembers which node the last options build used, so a content notification can be told apart
/// from one that has nothing to do with the offline page.
/// </summary>
internal sealed class PwaOfflinePageWatch
{
    private static readonly TimeSpan Trailing = TimeSpan.FromSeconds(2);

    private readonly PwaOptionsChangeTokenSource _changeToken;
    private readonly DistributedCache _distributedCache;
    private readonly ILogger<PwaOfflinePageWatch> _logger;
    private sealed record Watched(Guid Key, IReadOnlyList<int> Ids);

    private Watched? _watched;

    public PwaOfflinePageWatch(
        PwaOptionsChangeTokenSource changeToken,
        DistributedCache distributedCache,
        ILogger<PwaOfflinePageWatch> logger)
    {
        _changeToken = changeToken;
        _distributedCache = distributedCache;
        _logger = logger;
    }

    public Guid? Key => Volatile.Read(ref _watched)?.Key;

    public void Watch(Guid? key, IReadOnlyList<int> ids) =>
        Volatile.Write(ref _watched, key is { } k ? new Watched(k, ids) : null);

    /// <summary>True when one of the entities is the watched node or one of its ancestors.</summary>
    public bool Concerns(IEnumerable<IEntity> entities)
    {
        if (Volatile.Read(ref _watched) is not { } watched) return false;

        return entities.Any(e => e.Key == watched.Key || watched.Ids.Contains(e.Id));
    }

    // Rebuilds here at once, then once more shortly after: Umbraco's own published content and URL
    // caches may not have caught up with the notification when it arrives. Other servers are told the
    // way a save tells them.
    internal int Seen;
    internal int Fired;

    public void Changed(IEnumerable<IEntity> entities)
    {
        Interlocked.Increment(ref Seen);
        if (!Concerns(entities)) return;
        Interlocked.Increment(ref Fired);

        _changeToken.Fire();
        try
        {
            _distributedCache.RefreshAll(PwaSettingsCacheRefresher.UniqueId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA offline page changed but other servers could not be told.");
        }

        _ = Task.Delay(Trailing).ContinueWith(_ => _changeToken.Fire(), TaskScheduler.Default);
    }
}

/// <summary>
/// Rebuilds the options when the chosen offline page, or a page above it, is published, unpublished,
/// moved, trashed or deleted. Nothing happens for any other node.
/// </summary>
internal sealed class PwaOfflinePageHandler(PwaOfflinePageWatch watch) :
    INotificationHandler<ContentPublishedNotification>,
    INotificationHandler<ContentUnpublishedNotification>,
    INotificationHandler<ContentMovedNotification>,
    INotificationHandler<ContentMovedToRecycleBinNotification>,
    INotificationHandler<ContentDeletedNotification>
{
    public void Handle(ContentPublishedNotification notification) => watch.Changed(notification.PublishedEntities);

    public void Handle(ContentUnpublishedNotification notification) => watch.Changed(notification.UnpublishedEntities);

    public void Handle(ContentMovedNotification notification) =>
        watch.Changed(notification.MoveInfoCollection.Select(m => m.Entity));

    public void Handle(ContentMovedToRecycleBinNotification notification) =>
        watch.Changed(notification.MoveInfoCollection.Select(m => m.Entity));

    public void Handle(ContentDeletedNotification notification) => watch.Changed(notification.DeletedEntities);
}

/// <summary>
/// Options built before Umbraco's content caches were ready cannot have resolved the page. Firing
/// once the application has started makes the next read try again.
/// </summary>
internal sealed class PwaOfflinePageStartedHandler(PwaOfflinePageWatch watch, PwaOptionsChangeTokenSource changeToken)
    : INotificationHandler<UmbracoApplicationStartedNotification>
{
    public void Handle(UmbracoApplicationStartedNotification notification)
    {
        if (watch.Key is not null) changeToken.Fire();
    }
}
