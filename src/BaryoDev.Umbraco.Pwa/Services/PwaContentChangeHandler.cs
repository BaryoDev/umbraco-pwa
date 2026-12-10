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
/// was last published, removed again when the page is unpublished, trashed or deleted.
/// </summary>
/// <remarks>
/// Does nothing while <see cref="PwaContentSyncOptions.Enabled"/> is off. A failure here is logged
/// and swallowed, because an editor's publish must never fail over a feature that is advisory.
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
        Run(keys, record: true);
    }

    public void Handle(ContentUnpublishedNotification notification)
    {
        if (!Enabled) return;

        Run(notification.UnpublishedEntities.Select(c => c.Key).Distinct().ToList(), record: false);
    }

    public void Handle(ContentMovedToRecycleBinNotification notification)
    {
        if (!Enabled) return;

        Run(notification.MoveInfoCollection.Select(m => m.Entity.Key).Distinct().ToList(), record: false);
    }

    public void Handle(ContentDeletedNotification notification)
    {
        if (!Enabled) return;

        Run(notification.DeletedEntities.Select(c => c.Key).Distinct().ToList(), record: false);
    }

    private bool Enabled => _options.CurrentValue.ServiceWorker.ContentSync.Enabled;

    private void Run(List<Guid> keys, bool record)
    {
        if (keys.Count == 0) return;

        try
        {
            using var scope = _scopeProvider.CreateScope();
            var now = DateTime.UtcNow;

            foreach (var key in keys)
            {
                if (record)
                {
                    Upsert(scope, key, now);
                }
                else
                {
                    scope.Database.Execute(
                        $"DELETE FROM {PwaContentChangeDto.TableName} WHERE nodeKey = @0", key);
                }
            }

            scope.Complete();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PWA content change tracking could not record a publish.");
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
}
