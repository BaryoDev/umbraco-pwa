using BaryoDev.Umbraco.Pwa.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Infrastructure.Scoping;
using Umbraco.Extensions;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// Keeps the table the changes endpoint answers from: a row per published page with the time it
/// was last published. A row is removed again when the page is unpublished, trashed or deleted.
/// </summary>
/// <remarks>
/// Does nothing while <see cref="PwaContentSyncOptions.Enabled"/> is off. A failure here is logged
/// and swallowed, because an editor's publish must never fail over a feature that is advisory. Only
/// the key is read from the entities. Rows left behind by a descendant of a trashed or deleted page
/// are harmless: the endpoint checks the live node before it lists anything.
/// </remarks>
internal sealed class PwaContentChangeHandler :
    INotificationHandler<ContentPublishedNotification>,
    INotificationHandler<ContentUnpublishedNotification>,
    INotificationHandler<ContentMovedToRecycleBinNotification>,
    INotificationHandler<ContentDeletedNotification>
{
    private readonly IScopeProvider _scopeProvider;
    private readonly IOptionsMonitor<PwaOptions> _options;
    private readonly ILogger<PwaContentChangeHandler> _logger;

    public PwaContentChangeHandler(
        IScopeProvider scopeProvider,
        IOptionsMonitor<PwaOptions> options,
        ILogger<PwaContentChangeHandler> logger)
    {
        _scopeProvider = scopeProvider;
        _options = options;
        _logger = logger;
    }

    public void Handle(ContentPublishedNotification notification)
    {
        if (!Enabled) return;

        var keys = notification.PublishedEntities.Select(c => c.Key).Distinct().ToList();

        Run(scope =>
        {
            var now = DateTime.UtcNow;
            foreach (var key in keys) Upsert(scope, key, now);
        });
    }

    public void Handle(ContentUnpublishedNotification notification)
    {
        if (!Enabled) return;

        var keys = notification.UnpublishedEntities.Select(c => c.Key).Distinct().ToList();
        Run(scope => Remove(scope, keys));
    }

    public void Handle(ContentMovedToRecycleBinNotification notification)
    {
        if (!Enabled) return;

        var keys = notification.MoveInfoCollection.Select(m => m.Entity.Key).Distinct().ToList();
        Run(scope => Remove(scope, keys));
    }

    public void Handle(ContentDeletedNotification notification)
    {
        if (!Enabled) return;

        var keys = notification.DeletedEntities.Select(c => c.Key).Distinct().ToList();
        Run(scope => Remove(scope, keys));
    }

    private bool Enabled => _options.CurrentValue.ServiceWorker.ContentSync.Enabled;

    private void Run(Action<IScope> work)
    {
        try
        {
            using var scope = _scopeProvider.CreateScope();
            work(scope);
            scope.Complete();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PWA content change tracking could not update its table.");
        }
    }

    private static void Upsert(IScope scope, Guid key, DateTime now)
    {
        var existing = scope.Database.FirstOrDefault<PwaContentChangeDto>(
            scope.SqlContext.Sql()
                .Select<PwaContentChangeDto>()
                .From<PwaContentChangeDto>()
                .Where<PwaContentChangeDto>(x => x.NodeKey == key));

        if (existing is null)
        {
            scope.Database.Insert(new PwaContentChangeDto { NodeKey = key, PublishedAt = now });
            return;
        }

        existing.PublishedAt = now;
        scope.Database.Update(existing);
    }

    private static void Remove(IScope scope, List<Guid> keys)
    {
        foreach (var key in keys)
        {
            scope.Database.Execute($"DELETE FROM {PwaContentChangeDto.TableName} WHERE nodeKey = @0", key);
        }
    }
}
