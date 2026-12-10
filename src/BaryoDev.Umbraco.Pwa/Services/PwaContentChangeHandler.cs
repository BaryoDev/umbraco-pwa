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
/// was last published, its content path and whether it has a template. A row is removed again when
/// the page is unpublished, trashed or deleted, and its path follows the page when it is moved.
/// </summary>
/// <remarks>
/// Does nothing while <see cref="PwaContentSyncOptions.Enabled"/> is off. A failure here is logged
/// and swallowed, because an editor's publish must never fail over a feature that is advisory.
/// </remarks>
internal sealed class PwaContentChangeHandler :
    INotificationHandler<ContentPublishedNotification>,
    INotificationHandler<ContentUnpublishedNotification>,
    INotificationHandler<ContentMovedNotification>,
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

        var pages = notification.PublishedEntities
            .GroupBy(c => c.Key)
            .Select(g => g.First())
            .Select(c => new Page(c.Key, c.Path, c.TemplateId is > 0))
            .ToList();

        Run(scope =>
        {
            var now = DateTime.UtcNow;
            foreach (var page in pages) Upsert(scope, page, now);
        });
    }

    public void Handle(ContentUnpublishedNotification notification)
    {
        if (!Enabled) return;

        var keys = notification.UnpublishedEntities.Select(c => c.Key).Distinct().ToList();
        Run(scope => Remove(scope, keys, withDescendants: false));
    }

    public void Handle(ContentMovedNotification notification)
    {
        if (!Enabled) return;

        var moves = notification.MoveInfoCollection
            .Select(m => (OldPath: m.OriginalPath, NewPath: m.Entity.Path))
            .ToList();

        Run(scope =>
        {
            foreach (var (oldPath, newPath) in moves) Repath(scope, oldPath, newPath);
        });
    }

    public void Handle(ContentMovedToRecycleBinNotification notification)
    {
        if (!Enabled) return;

        var keys = notification.MoveInfoCollection.Select(m => m.Entity.Key).Distinct().ToList();
        var paths = notification.MoveInfoCollection.Select(m => m.OriginalPath).ToList();
        Run(scope =>
        {
            Remove(scope, keys, withDescendants: true);
            foreach (var path in paths) RemoveUnder(scope, path);
        });
    }

    public void Handle(ContentDeletedNotification notification)
    {
        if (!Enabled) return;

        var keys = notification.DeletedEntities.Select(c => c.Key).Distinct().ToList();
        Run(scope => Remove(scope, keys, withDescendants: true));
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

    private static void Upsert(IScope scope, Page page, DateTime now)
    {
        var existing = scope.Database.FirstOrDefault<PwaContentChangeDto>(
            scope.SqlContext.Sql()
                .Select<PwaContentChangeDto>()
                .From<PwaContentChangeDto>()
                .Where<PwaContentChangeDto>(x => x.NodeKey == page.Key));

        if (existing is null)
        {
            scope.Database.Insert(new PwaContentChangeDto
            {
                NodeKey = page.Key,
                PublishedAt = now,
                Path = page.Path,
                HasTemplate = page.HasTemplate,
            });
            return;
        }

        existing.PublishedAt = now;
        existing.Path = page.Path;
        existing.HasTemplate = page.HasTemplate;
        scope.Database.Update(existing);
    }

    // The notification names the moved node only. Its descendants are the rows under its old path.
    private static void Repath(IScope scope, string? oldPath, string newPath)
    {
        if (string.IsNullOrEmpty(oldPath) || oldPath == newPath) return;

        var rows = scope.Database.Fetch<PwaContentChangeDto>(
            $"SELECT * FROM {PwaContentChangeDto.TableName} WHERE path = @0 OR path LIKE @1",
            oldPath,
            oldPath + ",%");

        foreach (var row in rows)
        {
            row.Path = newPath + row.Path[oldPath.Length..];
            scope.Database.Update(row);
        }
    }

    private static void RemoveUnder(IScope scope, string? path)
    {
        if (string.IsNullOrEmpty(path)) return;

        scope.Database.Execute(
            $"DELETE FROM {PwaContentChangeDto.TableName} WHERE path LIKE @0", path + ",%");
    }

    private static void Remove(IScope scope, List<Guid> keys, bool withDescendants)
    {
        foreach (var key in keys)
        {
            var path = withDescendants ? StoredPath(scope, key) : null;

            scope.Database.Execute($"DELETE FROM {PwaContentChangeDto.TableName} WHERE nodeKey = @0", key);

            if (!string.IsNullOrEmpty(path))
            {
                scope.Database.Execute(
                    $"DELETE FROM {PwaContentChangeDto.TableName} WHERE path LIKE @0", path + ",%");
            }
        }
    }

    private static string? StoredPath(IScope scope, Guid key) =>
        scope.Database.FirstOrDefault<PwaContentChangeDto>(
            scope.SqlContext.Sql()
                .Select<PwaContentChangeDto>()
                .From<PwaContentChangeDto>()
                .Where<PwaContentChangeDto>(x => x.NodeKey == key))?.Path;

    private sealed record Page(Guid Key, string Path, bool HasTemplate);
}
