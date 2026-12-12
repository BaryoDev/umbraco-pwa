using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Entities;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// What a media item is: its name, the site-relative URL of its file and when it was last saved.
/// <see cref="Problem"/> says why it cannot be used. <see cref="Transient"/> marks a failed lookup
/// that is worth trying again rather than remembering.
/// </summary>
internal sealed record PwaIconSource(
    string? Name,
    string? Problem,
    string? Url,
    DateTime UpdateDate = default,
    bool Transient = false,
    IReadOnlyList<int>? PathIds = null);

internal interface IPwaIconSourceResolver
{
    /// <summary>Never throws.</summary>
    PwaIconSource Resolve(Guid mediaKey);
}

internal sealed record PwaIconFile(string Src, string Sizes, string Type, string Purpose);

internal sealed record PwaMediaIcons(string? Name, string? Problem, IReadOnlyList<PwaIconFile> Files, bool Transient = false, IReadOnlyList<int>? PathIds = null)
{
    public const string AnyPurpose = "any";
    public const string AppleTouchPurpose = "apple-touch-icon";

    public bool Ok => Problem is null && Files.Count > 0;
}

internal interface IPwaIconResolver
{
    /// <summary>The icons for a media item, remembered until <see cref="Forget"/>. Never throws.</summary>
    PwaMediaIcons Resolve(Guid mediaKey);

    /// <summary>The same answer worked out now, for a save that has to be refused or accepted.</summary>
    PwaMediaIcons Check(Guid mediaKey);

    void Forget();
}

/// <summary>
/// Turns one media item into icon URLs of Umbraco's own image pipeline. Nothing is written anywhere:
/// the pipeline resizes on request and caches what it makes.
/// </summary>
internal sealed class PwaIconResolver : IPwaIconResolver
{
    internal static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".webp", ".gif"];

    private readonly IPwaIconSourceResolver _sources;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PwaIconResolver> _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, (PwaMediaIcons Icons, DateTimeOffset Expires)> _cache = new();

    private readonly object _cacheLock = new();
    private long _generation;

    /// <summary>How long an answer is kept, so a server that missed a notification catches up.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public PwaIconResolver(
        IPwaIconSourceResolver sources,
        IServiceScopeFactory scopes,
        ILogger<PwaIconResolver> logger,
        TimeProvider? time = null)
    {
        _sources = sources;
        _scopes = scopes;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public PwaMediaIcons Resolve(Guid mediaKey)
    {
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(mediaKey, out var cached) && cached.Expires > now) return cached.Icons;

        long generation;
        lock (_cacheLock) generation = _generation;

        var result = Check(mediaKey);
        if (!result.Transient)
        {
            lock (_cacheLock)
            {
                if (_generation == generation) _cache[mediaKey] = (result, now + Lifetime);
            }
        }

        return result;
    }

    public PwaMediaIcons Check(Guid mediaKey)
    {
        var source = _sources.Resolve(mediaKey);
        if (source.Problem is not null || string.IsNullOrWhiteSpace(source.Url))
        {
            return Unusable(source.Name, source.Problem ?? "That media item has no image file.", source.Transient, source.PathIds);
        }

        var url = source.Url;
        var path = url.Split('?', '#')[0];
        if (!IsSitePath(url))
        {
            return Unusable(source.Name, "The file of that media item has no address on this site.", ids: source.PathIds);
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".svg")
        {
            return Unusable(source.Name, "An SVG cannot be used here. Export it as a PNG and choose that image.", ids: source.PathIds);
        }

        if (!Extensions.Contains(extension))
        {
            return Unusable(source.Name, "Choose a PNG, JPG, WEBP or GIF image.", ids: source.PathIds);
        }

        try
        {
            using var scope = _scopes.CreateScope();
            var generator = scope.ServiceProvider.GetRequiredService<IImageUrlGenerator>();
            var stamp = Stamp(source.UpdateDate);

            var any192 = Build(generator, url, 192, stamp);
            var any512 = Build(generator, url, 512, stamp);
            var apple = Build(generator, url, 180, stamp);
            if (any192 is null || any512 is null || apple is null)
            {
                return Unusable(source.Name, "This site's image pipeline gave no address for that image.", ids: source.PathIds);
            }

            return new PwaMediaIcons(source.Name, null,
            [
                new PwaIconFile(any192, "192x192", "image/png", PwaMediaIcons.AnyPurpose),
                new PwaIconFile(any512, "512x512", "image/png", PwaMediaIcons.AnyPurpose),
                new PwaIconFile(apple, "180x180", "image/png", PwaMediaIcons.AppleTouchPurpose),
            ], false, source.PathIds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon URLs could not be built.");
            return Unusable(source.Name, "The image pipeline could not be asked just now. Try again in a moment.", transient: true, ids: source.PathIds);
        }
    }

    public void Forget()
    {
        lock (_cacheLock)
        {
            _generation++;
            _cache.Clear();
        }
    }

    // The options are only ever set through the members that exist on every supported Umbraco.
    private static string? Build(IImageUrlGenerator generator, string mediaUrl, int size, string stamp)
    {
        var url = generator.GetImageUrl(new ImageUrlGenerationOptions(mediaUrl)
        {
            Width = size,
            Height = size,
            ImageCropMode = ImageCropMode.Pad,
            FurtherOptions = "format=png",
            CacheBusterValue = stamp,
        });

        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    // Short, and different for every save of the item, so a browser fetches the new image.
    internal static string Stamp(DateTime updated)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(updated.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }

    private static bool IsSitePath(string url) =>
        url.Length > 1
        && url[0] == '/'
        && url[1] != '/'
        && url[1] != '\\'
        && !url.Contains('\\')
        && !url.Any(PwaAssetGenerator.IsSpaceOrControl);

    private static PwaMediaIcons Unusable(string? name, string problem, bool transient = false, IReadOnlyList<int>? ids = null) =>
        new(name, problem, [], transient, ids);
}

/// <summary>
/// Finds the file of a media item through Umbraco's services. Only the path Umbraco stores is read.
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
            if (entity is null) return new PwaIconSource(null, "That media item no longer exists.", null);

            var ids = PathIds(entity);
            if (entity.Trashed) return new PwaIconSource(entity.Name, "That media item is in the recycle bin.", null, PathIds: ids);

            var media = services.GetRequiredService<IMediaService>().GetById(entity.Id);
            if (media is null) return new PwaIconSource(entity.Name, "That media item no longer exists.", null, PathIds: ids);

            var path = FilePath(media.GetValue<string>("umbracoFile"));
            if (path is null) return new PwaIconSource(entity.Name, "That media item has no image file.", null, PathIds: ids);

            return new PwaIconSource(entity.Name, null, path, media.UpdateDate, PathIds: ids);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon media item could not be looked up.");
            return new PwaIconSource(null, "That media item could not be checked just now. Try again in a moment.", null, Transient: true);
        }
    }

    internal static int[] PathIds(ITreeEntity entity) =>
        entity.Path.Split(',')
            .Select(p => int.TryParse(p, out var id) ? id : (int?)null)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Append(entity.Id)
            .Distinct()
            .ToArray();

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
}

/// <summary>
/// Remembers which media item the last options build used, so a media notification can be told
/// apart from one that has nothing to do with the icons.
/// </summary>
internal sealed class PwaIconsWatch
{
    private sealed record Watched(Guid Key, IReadOnlyList<int> Ids);

    private readonly PwaOptionsRebuilder _rebuilder;
    private readonly DistributedCache _distributedCache;
    private readonly ILogger<PwaIconsWatch> _logger;
    private readonly IPwaIconResolver? _icons;
    private Watched? _watched;

    public PwaIconsWatch(
        PwaOptionsRebuilder rebuilder,
        DistributedCache distributedCache,
        ILogger<PwaIconsWatch> logger,
        IPwaIconResolver? icons = null)
    {
        _rebuilder = rebuilder;
        _distributedCache = distributedCache;
        _logger = logger;
        _icons = icons;
    }

    public void Watch(Guid? key, IReadOnlyList<int>? ids = null) =>
        Volatile.Write(ref _watched, key is { } k ? new Watched(k, ids ?? []) : null);

    /// <summary>True when one of the entities is the watched item or a folder above it.</summary>
    public bool Concerns(IEnumerable<IEntity> entities) =>
        Volatile.Read(ref _watched) is { } watched
        && entities.Any(e => e.Key == watched.Key || watched.Ids.Contains(e.Id));

    // Runs on an editor's saving thread, so nothing may throw out of it.
    public void Changed(IEnumerable<IEntity> entities)
    {
        try
        {
            if (!Concerns(entities)) return;

            _icons?.Forget();
            _rebuilder.RebuildNowAndAgain(() => _icons?.Forget());
            _distributedCache.RefreshAll(PwaSettingsCacheRefresher.UniqueId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon image changed but the options could not be rebuilt or other servers told.");
        }
    }
}

/// <summary>
/// Rebuilds the options when the chosen icon image is saved, moved, trashed or deleted. A save moves
/// the item's update date, which changes the cache buster in every icon URL.
/// </summary>
internal sealed class PwaIconsHandler(PwaIconsWatch watch) :
    INotificationHandler<MediaSavedNotification>,
    INotificationHandler<MediaMovedNotification>,
    INotificationHandler<MediaMovedToRecycleBinNotification>,
    INotificationHandler<MediaDeletedNotification>
{
    public void Handle(MediaSavedNotification notification) => watch.Changed(notification.SavedEntities);

    public void Handle(MediaMovedNotification notification) =>
        watch.Changed(notification.MoveInfoCollection.Select(m => m.Entity));

    public void Handle(MediaMovedToRecycleBinNotification notification) =>
        watch.Changed(notification.MoveInfoCollection.Select(m => m.Entity));

    public void Handle(MediaDeletedNotification notification) => watch.Changed(notification.DeletedEntities);
}
