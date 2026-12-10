using System.Collections.Concurrent;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Shouldly;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>Media items as the icon generator sees them: a name and the bytes of a file.</summary>
internal sealed class TestIconSources : IPwaIconSourceResolver
{
    public static readonly TestIconSources Instance = new();

    private readonly ConcurrentDictionary<Guid, PwaIconSource> _items = new();

    public Guid Add(byte[] file, string name = "Test logo")
    {
        var key = Guid.NewGuid();
        Replace(key, file, name);
        return key;
    }

    private static long _stamp;

    // Every replacement is a later save of the item, as it is for a real media item.
    public void Replace(Guid key, byte[] file, string name = "Test logo") =>
        _items[key] = new PwaIconSource(
            name,
            null,
            () => new MemoryStream(file, writable: false),
            new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Interlocked.Increment(ref _stamp)));

    public void Remove(Guid key) => _items.TryRemove(key, out _);

    public PwaIconSource Resolve(Guid mediaKey) =>
        _items.TryGetValue(mediaKey, out var source)
            ? source
            : new PwaIconSource(null, "That media item no longer exists.", null);
}

internal sealed class StubWebHost(string? webRoot) : IWebHostEnvironment
{
    public string WebRootPath { get; set; } = webRoot!;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string ApplicationName { get; set; } = "Stub";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string ContentRootPath { get; set; } = Path.GetTempPath();
    public string EnvironmentName { get; set; } = "Development";
}

internal static class TestImages
{
    public static byte[] Png(int width, int height, Rgba32 colour)
    {
        using var image = new Image<Rgba32>(width, height, colour);
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }

    // Resampling a flat colour can move a channel by one, so colours are compared with a small margin.
    public static void ShouldBeNear(Rgba32 actual, Rgba32 expected)
    {
        Math.Abs(actual.R - expected.R).ShouldBeLessThanOrEqualTo(3);
        Math.Abs(actual.G - expected.G).ShouldBeLessThanOrEqualTo(3);
        Math.Abs(actual.B - expected.B).ShouldBeLessThanOrEqualTo(3);
        Math.Abs(actual.A - expected.A).ShouldBeLessThanOrEqualTo(3);
    }

    public static readonly Rgba32 Red = new(220, 20, 20, 255);
    public static readonly Rgba32 Blue = new(20, 20, 220, 255);
    public static readonly Rgba32 Clear = new(0, 0, 0, 0);
}
