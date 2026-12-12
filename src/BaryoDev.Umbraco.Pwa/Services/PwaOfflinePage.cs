using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
    IReadOnlyList<int> PathIds,
    DateTime? Updated = null,
    bool Failed = false);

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

            return Judge(url, content.Name, ids, content.UpdateDate);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA offline page could not be looked up.");
            return new PwaOfflinePage(false, null, null, "That page could not be checked just now. Try again in a moment.", [], null, true);
        }
    }

    /// <summary>Decides what the URL Umbraco gave for the page means. Split out so it can be tested without a site.</summary>
    internal static PwaOfflinePage Judge(string? url, string? name, IReadOnlyList<int> ids, DateTime updated)
    {
        if (IsAbsolute(url))
        {
            return Unusable(
                ids,
                "That page sits under a hostname. The offline page must be reachable at a relative URL on every hostname, so a page under a hostname cannot be used yet.");
        }

        if (string.IsNullOrWhiteSpace(url) || url == "#" || !PwaAssetGenerator.IsValidImportScript(url))
        {
            return Unusable(ids, "That page is not published or has no URL on this site.");
        }

        return new PwaOfflinePage(true, name, url, null, ids, updated);
    }

    private static bool IsAbsolute(string? url) =>
        url is not null
        && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("//", StringComparison.Ordinal));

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
/// Rebuilds the options now and once more shortly after, because Umbraco's own published content,
/// URL and public access caches may not have caught up when the notification arrives. The second
/// rebuild is scheduled without the caller's execution context, so no ambient scope follows it onto
/// a pool thread. A burst shares one, and it never runs once the host is stopping. Nothing here
/// throws into the caller.
/// </summary>
internal sealed class PwaOptionsRebuilder
{
    private static readonly TimeSpan Later = TimeSpan.FromSeconds(2);

    private readonly PwaOptionsChangeTokenSource _changeToken;
    private readonly ILogger<PwaOptionsRebuilder> _logger;
    private readonly object _gate = new();
    private IDisposable? _timer;
    private bool _stopping;
    private Action? _beforeAgain;
    private long _beforeGeneration;

    public PwaOptionsRebuilder(
        PwaOptionsChangeTokenSource changeToken,
        IHostApplicationLifetime lifetime,
        ILogger<PwaOptionsRebuilder> logger)
    {
        _changeToken = changeToken;
        _logger = logger;
        lifetime.ApplicationStopping.Register(() =>
        {
            lock (_gate)
            {
                _stopping = true;
                _timer?.Dispose();
                _timer = null;
            }
        });
    }

    private int _settled = 1;
    private long _generation;

    /// <summary>Starts the delayed rebuild. Replaceable so a test can decide when it fires.</summary>
    internal Func<TimeSpan, Action, IDisposable> StartTimer { get; set; } = static (due, run) =>
        new Timer(_ => run(), null, due, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// False from an immediate rebuild until the delayed one runs. Any other rebuild, and a fresh
    /// start, is settled, so the revision derived from it is stable.
    /// </summary>
    public bool Settled => Volatile.Read(ref _settled) == 1;

    public void RebuildNowAndAgain(Action? beforeAgain = null)
    {
        Rebuild();
        Schedule(unsettle: true, beforeAgain);
    }

    /// <summary>One rebuild shortly from now, without the immediate one.</summary>
    public void RebuildLater() => Schedule(unsettle: false);

    private void Rebuild()
    {
        try
        {
            _changeToken.Fire();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA options could not be rebuilt.");
        }
    }

    // Each call replaces the pending timer, so a callback already on its way can tell it is not the
    // newest and leaves both the timer and the settled flag alone.
    private void Schedule(bool unsettle, Action? beforeAgain = null)
    {
        try
        {
            lock (_gate)
            {
                if (unsettle) Volatile.Write(ref _settled, 0);
                if (_stopping) return;

                _timer?.Dispose();
                _timer = null;
                var generation = ++_generation;

                // The replaced timer's callback moves to the new generation, so none is lost.
                if (beforeAgain is not null)
                {
                    var earlier = _beforeAgain;
                    _beforeAgain = earlier is null ? beforeAgain : () => { earlier(); beforeAgain(); };
                }

                _beforeGeneration = generation;

                AsyncFlowControl? suppressed = ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.SuppressFlow();
                try
                {
                    _timer = StartTimer(Later, () => OnTimer(generation));
                }
                finally
                {
                    suppressed?.Undo();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The second PWA options rebuild could not be scheduled.");
        }
    }

    private void OnTimer(long generation)
    {
        Action? before = null;
        lock (_gate)
        {
            if (_stopping || generation != _generation) return;

            if (_beforeGeneration == generation) before = _beforeAgain;
            _beforeAgain = null;
            _timer?.Dispose();
            _timer = null;
            Volatile.Write(ref _settled, 1);
        }

        try
        {
            before?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The step before the second PWA options rebuild failed.");
        }

        Rebuild();
    }
}

/// <summary>
/// Remembers which node the last options build used, so a content notification can be told apart
/// from one that has nothing to do with the offline page.
/// </summary>
internal sealed class PwaOfflinePageWatch
{
    private readonly PwaOptionsRebuilder _rebuilder;
    private readonly DistributedCache _distributedCache;
    private readonly ILogger<PwaOfflinePageWatch> _logger;
    private sealed record Watched(Guid Key, IReadOnlyList<int> Ids);

    private Watched? _watched;

    public PwaOfflinePageWatch(
        PwaOptionsRebuilder rebuilder,
        DistributedCache distributedCache,
        ILogger<PwaOfflinePageWatch> logger)
    {
        _rebuilder = rebuilder;
        _distributedCache = distributedCache;
        _logger = logger;
    }

    public Guid? Key => Volatile.Read(ref _watched)?.Key;

    /// <summary>False between a rebuild caused by a notification and the delayed one after it.</summary>
    public bool Settled => _rebuilder.Settled;

    private int _retried;

    /// <summary>
    /// A lookup that failed gets one retry, never a loop: the flag is cleared by a lookup that
    /// worked or by a change that concerns the page.
    /// </summary>
    public void Watch(Guid? key, IReadOnlyList<int> ids, bool failed = false)
    {
        // A failed lookup knows nothing new, so the ids it had stay.
        var previous = Volatile.Read(ref _watched);
        var kept = failed && previous is not null && previous.Key == key ? previous.Ids : ids;
        Volatile.Write(ref _watched, key is { } k ? new Watched(k, kept) : null);

        if (!failed)
        {
            Volatile.Write(ref _retried, 0);
            return;
        }

        if (key is not null && Interlocked.Exchange(ref _retried, 1) == 0) _rebuilder.RebuildLater();
    }

    /// <summary>Rebuilds when a content node is chosen, for changes that carry nothing to tell it apart by.</summary>
    public void SettingsChanged() => Changed(() => Key is not null);

    /// <summary>True when one of the entities is the watched node or one of its ancestors.</summary>
    public bool Concerns(IEnumerable<IEntity> entities)
    {
        if (Volatile.Read(ref _watched) is not { } watched) return false;

        return entities.Any(e => e.Key == watched.Key || watched.Ids.Contains(e.Id));
    }

    /// <summary>True when an entry protects the watched node or one of its ancestors.</summary>
    public bool ConcernsAccess(IEnumerable<PublicAccessEntry> entries)
    {
        if (Volatile.Read(ref _watched) is not { } watched) return false;

        return entries.Any(e => watched.Ids.Contains(e.ProtectedNodeId));
    }

    public void Changed(IEnumerable<IEntity> entities) => Changed(() => Concerns(entities));

    public void AccessChanged(IEnumerable<PublicAccessEntry> entries) => Changed(() => ConcernsAccess(entries));

    // Rebuilds here at once, then once more shortly after. Other servers are told the way a save
    // tells them. This runs on an editor's publishing thread, so nothing may throw out of it.
    private void Changed(Func<bool> concerns)
    {
        try
        {
            if (!concerns()) return;

            Volatile.Write(ref _retried, 0);
            _rebuilder.RebuildNowAndAgain();
            _distributedCache.RefreshAll(PwaSettingsCacheRefresher.UniqueId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA offline page changed but the options could not be rebuilt or other servers told.");
        }
    }
}

/// <summary>
/// Rebuilds the options when the chosen offline page, or a page above it, is published, unpublished,
/// moved, trashed or deleted, or when member protection is added or removed on it or above it. Nothing happens for any other node.
/// </summary>
internal sealed class PwaOfflinePageHandler(PwaOfflinePageWatch watch) :
    INotificationHandler<ContentPublishedNotification>,
    INotificationHandler<ContentUnpublishedNotification>,
    INotificationHandler<ContentMovedNotification>,
    INotificationHandler<ContentMovedToRecycleBinNotification>,
    INotificationHandler<ContentDeletedNotification>,
    INotificationHandler<PublicAccessEntrySavedNotification>,
    INotificationHandler<PublicAccessEntryDeletedNotification>,
    INotificationHandler<DomainSavedNotification>,
    INotificationHandler<DomainDeletedNotification>,
    INotificationHandler<LanguageSavedNotification>,
    INotificationHandler<LanguageDeletedNotification>
{
    public void Handle(DomainSavedNotification notification) => watch.SettingsChanged();

    public void Handle(DomainDeletedNotification notification) => watch.SettingsChanged();

    public void Handle(LanguageSavedNotification notification) => watch.SettingsChanged();

    public void Handle(LanguageDeletedNotification notification) => watch.SettingsChanged();

    public void Handle(ContentPublishedNotification notification) => watch.Changed(notification.PublishedEntities);

    public void Handle(ContentUnpublishedNotification notification) => watch.Changed(notification.UnpublishedEntities);

    public void Handle(ContentMovedNotification notification) =>
        watch.Changed(notification.MoveInfoCollection.Select(m => m.Entity));

    public void Handle(ContentMovedToRecycleBinNotification notification) =>
        watch.Changed(notification.MoveInfoCollection.Select(m => m.Entity));

    public void Handle(ContentDeletedNotification notification) => watch.Changed(notification.DeletedEntities);

    public void Handle(PublicAccessEntrySavedNotification notification) => watch.AccessChanged(notification.SavedEntities);

    public void Handle(PublicAccessEntryDeletedNotification notification) => watch.AccessChanged(notification.DeletedEntities);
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
