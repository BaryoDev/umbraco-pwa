using System.Collections.Concurrent;
using BaryoDev.Umbraco.Pwa.Services;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>Media items as the icon lookup sees them: a name, a file path and a save time.</summary>
internal sealed class TestIconSources : IPwaIconSourceResolver
{
    public static readonly TestIconSources Instance = new();

    private readonly ConcurrentDictionary<Guid, PwaIconSource> _items = new();

    private static long _stamp;

    public Guid Add(string? url = "/media/test/logo.png", string name = "Test logo", string? problem = null)
    {
        var key = Guid.NewGuid();
        Replace(key, url, name, problem);
        return key;
    }

    // Every replacement is a later save of the item, as it is for a real media item.
    public void Replace(Guid key, string? url = "/media/test/logo.png", string name = "Test logo", string? problem = null) =>
        _items[key] = new PwaIconSource(
            name,
            problem,
            url,
            UpdateDate: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Interlocked.Increment(ref _stamp)));

    public void Remove(Guid key) => _items.TryRemove(key, out _);

    public PwaIconSource Resolve(Guid mediaKey) =>
        _items.TryGetValue(mediaKey, out var source)
            ? source
            : new PwaIconSource(null, "That media item no longer exists.", null);
}
