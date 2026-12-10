using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Entities;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// Finds the file of a media item. The path is read from the item and opened through the media file
/// system, so nothing a caller sends decides which file is read.
/// </summary>
internal sealed class PwaMediaIconSource : IPwaIconSourceResolver
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PwaMediaIconSource> _logger;

    public PwaMediaIconSource(IServiceScopeFactory scopes, ILogger<PwaMediaIconSource> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public PwaIconSource Resolve(Guid mediaKey)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var services = scope.ServiceProvider;

            var entity = services.GetRequiredService<IEntityService>().Get(mediaKey, UmbracoObjectTypes.Media);
            if (entity is null) return Unusable(null, "That media item no longer exists.");
            if (entity.Trashed) return Unusable(entity.Name, "That media item is in the recycle bin.");

            var media = services.GetRequiredService<IMediaService>().GetById(entity.Id);
            if (media is null) return Unusable(entity.Name, "That media item no longer exists.");

            var path = FilePath(media.GetValue<string>("umbracoFile"));
            if (path is null) return Unusable(entity.Name, "That media item has no image file.");

            var files = services.GetRequiredService<MediaFileManager>().FileSystem;
            // Umbraco's own mapping from a stored URL to a path first, then the usual layouts.
            var relative = Candidates(path).Prepend(files.GetRelativePath(path.Split('?', '#')[0]))
                .FirstOrDefault(p => !string.IsNullOrEmpty(p) && !p.Contains("..", StringComparison.Ordinal) && files.FileExists(p));
            if (relative is null) return Unusable(entity.Name, "The file of that media item could not be found.");

            return new PwaIconSource(entity.Name, null, () => files.OpenFile(relative));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon media item could not be looked up.");
            return Unusable(null, "That media item could not be checked just now. Try again in a moment.");
        }
    }

    private static PwaIconSource Unusable(string? name, string problem) => new(name, problem, null);

    // A plain path, or image cropper JSON with a src member.
    internal static string? FilePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var text = value.Trim();
        if (text[0] != '{') return text;

        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("src", out var src)
                && src.ValueKind == JsonValueKind.String
                    ? src.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The stored path is a URL such as /media/abc123/logo.png. The file system wants the part under
    // the media root, which is the last two segments with Umbraco's path schemes.
    internal static IEnumerable<string> Candidates(string path)
    {
        var clean = path.Split('?', '#')[0].Replace('\\', '/');
        if (clean.Contains("..", StringComparison.Ordinal)) yield break;

        var segments = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) yield break;

        if (clean.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
        {
            yield return string.Join('/', segments.Skip(1));
        }

        if (segments.Length >= 2) yield return string.Join('/', segments.TakeLast(2));
    }
}

/// <summary>
/// Remembers which media item the last options build used, so a media notification can be told
/// apart from one that has nothing to do with the icons.
/// </summary>
internal sealed class PwaIconsWatch
{
    private sealed record Watched(Guid Key);

    private readonly PwaOptionsRebuilder _rebuilder;
    private readonly DistributedCache _distributedCache;
    private readonly ILogger<PwaIconsWatch> _logger;
    private Watched? _watched;

    public PwaIconsWatch(
        PwaOptionsRebuilder rebuilder,
        DistributedCache distributedCache,
        ILogger<PwaIconsWatch> logger)
    {
        _rebuilder = rebuilder;
        _distributedCache = distributedCache;
        _logger = logger;
    }

    public void Watch(Guid? key) => Volatile.Write(ref _watched, key is { } k ? new Watched(k) : null);

    public bool Concerns(IEnumerable<IEntity> entities) =>
        Volatile.Read(ref _watched) is { } watched && entities.Any(e => e.Key == watched.Key);

    // Runs on an editor's saving thread, so nothing may throw out of it.
    public void Changed(IEnumerable<IEntity> entities)
    {
        try
        {
            if (!Concerns(entities)) return;

            _rebuilder.RebuildNowAndAgain();
            _distributedCache.RefreshAll(PwaSettingsCacheRefresher.UniqueId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon image changed but the options could not be rebuilt or other servers told.");
        }
    }
}

/// <summary>
/// Rebuilds the options when the chosen icon image is saved, trashed or deleted. A saved image with
/// a new file gets new icons, because the generated file names follow the file's bytes.
/// </summary>
internal sealed class PwaIconsHandler(PwaIconsWatch watch) :
    INotificationHandler<MediaSavedNotification>,
    INotificationHandler<MediaMovedToRecycleBinNotification>,
    INotificationHandler<MediaDeletedNotification>
{
    public void Handle(MediaSavedNotification notification) => watch.Changed(notification.SavedEntities);

    public void Handle(MediaMovedToRecycleBinNotification notification) =>
        watch.Changed(notification.MoveInfoCollection.Select(m => m.Entity));

    public void Handle(MediaDeletedNotification notification) => watch.Changed(notification.DeletedEntities);
}
