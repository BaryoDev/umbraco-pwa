using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace BaryoDev.Umbraco.Pwa.Services;

internal static class PwaIconPurpose
{
    internal const string AppleTouch = "apple-touch-icon";
}

internal sealed record PwaIconFile(string Src, string Sizes, string Type, string Purpose);

/// <summary>
/// Either the files, or a <see cref="Problem"/> saying why there are none. <see cref="Missing"/> is
/// set by a lookup when the source is fine and the files are not on this server yet.
/// </summary>
internal sealed record PwaIconResult(
    string? Name,
    IReadOnlyList<PwaIconFile> Files,
    string? Problem,
    bool Missing = false)
{
    public bool Ok => Problem is null && !Missing;
}

/// <summary><see cref="Updated"/> is the media item's update date, when the source knows one.</summary>
internal sealed record PwaIconSource(string? Name, string? Problem, Func<Stream>? Open, DateTime? Updated = null);

internal interface IPwaIconSourceResolver
{
    /// <summary>Never throws. The file is only reachable through the media item itself.</summary>
    PwaIconSource Resolve(Guid mediaKey);
}

internal interface IPwaIconGenerator
{
    /// <summary>Never throws. Writes nothing unless every file was made.</summary>
    PwaIconResult Generate(Guid mediaKey, string? backgroundColour);

    /// <summary>
    /// Never throws. Names the files that would be generated, when all of them are already on disk.
    /// Reuses the last answer for the same media item and colour until <see cref="Forget"/>.
    /// </summary>
    PwaIconResult Find(Guid mediaKey, string? backgroundColour);

    /// <summary>Never throws. Checks the source against the limits and writes nothing.</summary>
    PwaIconResult Validate(Guid mediaKey);

    /// <summary>Deletes every file this generator made, and nothing else.</summary>
    void RemoveAll();

    /// <summary>Drops the remembered answer of <see cref="Find"/>, so the next one looks at the media item again.</summary>
    void Forget();

    /// <summary>Generates off the calling thread. <paramref name="onDone"/> runs only after a success.</summary>
    void RegenerateInBackground(Guid mediaKey, string? backgroundColour, Action onDone);
}

/// <summary>
/// Makes the install icons from one editor-chosen image. The image is untrusted input: its size and
/// dimensions are checked before it is decoded, and nothing from a request reaches a file name.
/// </summary>
internal sealed class PwaIconGenerator : IPwaIconGenerator
{
    internal const int GeneratorVersion = 1;
    internal const long MaxFileBytes = 10 * 1024 * 1024;
    internal const long MaxPixels = 20_000_000;
    internal const int MinSide = 512;
    internal const int AppleSize = 180;

    // The artwork of the maskable icon fits the middle 80 percent of 512, rounded down to an even
    // number so it centres on whole pixels.
    internal const int MaskableInner = 408;

    internal const string Folder = "baryodev-pwa/icons";

    internal static readonly TimeSpan OtherHashAge = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan TempAge = TimeSpan.FromHours(1);
    internal static readonly TimeSpan WriteRetry = TimeSpan.FromMinutes(5);

    private static readonly Regex OwnFile = new(
        @"^(icon-192|icon-512|icon-512-maskable|apple-touch-icon)\.[0-9a-f]{10}\.png$",
        RegexOptions.CultureInvariant);

    private static readonly Regex OwnTemp = new(
        @"^(icon-192|icon-512|icon-512-maskable|apple-touch-icon)\.[0-9a-f]{10}\.png\.[0-9a-f]{32}\.tmp$",
        RegexOptions.CultureInvariant);

    private static readonly Regex HexColour = new(
        "^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", RegexOptions.CultureInvariant);

    private sealed record Spec(string Stem, int Size, int Inner, bool Opaque, string Purpose);

    private sealed record Resolved(Guid Key, DateTime? Updated, string Colour, string Hash, string? Name, bool Stale);

    private static readonly Spec[] Specs =
    [
        new("icon-192", 192, 192, false, "any"),
        new("icon-512", 512, 512, false, "any"),
        new("icon-512-maskable", 512, MaskableInner, true, "maskable"),
        new("apple-touch-icon", AppleSize, AppleSize, true, PwaIconPurpose.AppleTouch),
    ];

    private readonly IPwaIconSourceResolver _source;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<PwaIconGenerator> _logger;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly object _gate = new();
    private readonly object _queueGate = new();
    private (Guid Key, string Colour, Action OnDone)? _pending;
    private (Guid Key, string Colour)? _current;
    private bool _worker;
    private int _epoch;
    private DateTime _writeFailedAt = DateTime.MinValue;
    private Resolved? _resolved;

    public PwaIconGenerator(
        IPwaIconSourceResolver source,
        IWebHostEnvironment environment,
        ILogger<PwaIconGenerator> logger,
        IHostApplicationLifetime? lifetime = null)
    {
        _source = source;
        _environment = environment;
        _logger = logger;
        _lifetime = lifetime;
    }

    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    internal void ClearWriteFailure() => _writeFailedAt = DateTime.MinValue;

    public PwaIconResult Generate(Guid mediaKey, string? backgroundColour) =>
        Generate(mediaKey, backgroundColour, CancellationToken.None, null);

    private PwaIconResult Generate(Guid mediaKey, string? backgroundColour, CancellationToken cancel, int? epoch)
    {
        try
        {
            lock (_gate) return GenerateCore(mediaKey, backgroundColour, cancel, epoch);
        }
        catch (OperationCanceledException)
        {
            return Fail(null, "The icons were not generated because the site is stopping.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icons could not be generated.");
            return Fail(null, "The icons could not be generated just now. Check the site log for the reason.");
        }
    }

    public PwaIconResult Validate(Guid mediaKey)
    {
        try
        {
            var (source, problem) = Usable(mediaKey);
            if (problem is not null) return Fail(source.Name, problem);

            var (bytes, readProblem) = Read(source);
            if (bytes is null) return Fail(source.Name, readProblem!);

            return Inspect(bytes) is { } refused
                ? Fail(source.Name, refused)
                : new PwaIconResult(source.Name, [], null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon source could not be checked.");
            return Fail(null, "The icons could not be checked just now.");
        }
    }

    public void Forget()
    {
        var old = Volatile.Read(ref _resolved);
        if (old is not null) Volatile.Write(ref _resolved, old with { Stale = true });
    }

    public PwaIconResult Find(Guid mediaKey, string? backgroundColour)
    {
        try
        {
            ParseColour(backgroundColour, out var normalised);

            var cached = Volatile.Read(ref _resolved);
            if (cached is { Stale: false } && cached.Key == mediaKey && cached.Colour == normalised)
            {
                return OnDisk(cached);
            }

            var (source, problem) = Usable(mediaKey);
            if (problem is not null) return Fail(source.Name, problem);

            // Same item, same colour and the item has not been saved since: the hash still holds.
            if (cached is not null && cached.Key == mediaKey && cached.Colour == normalised
                && source.Updated is not null && cached.Updated == source.Updated)
            {
                var kept = cached with { Name = source.Name, Stale = false };
                Volatile.Write(ref _resolved, kept);
                return OnDisk(kept);
            }

            var (bytes, readProblem) = Read(source);
            if (bytes is null) return Fail(source.Name, readProblem!);

            var fresh = new Resolved(mediaKey, source.Updated, normalised, Hash(bytes, normalised), source.Name, false);
            Volatile.Write(ref _resolved, fresh);
            return OnDisk(fresh);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon files could not be looked up.");
            return Fail(null, "The icons could not be checked just now.");
        }
    }

    private PwaIconResult OnDisk(Resolved resolved)
    {
        var root = WebRoot();
        if (root is null) return Fail(resolved.Name, NoWebRoot);

        var files = Files(resolved.Hash);
        return files.All(f => File.Exists(PathOf(root, f.Src)))
            ? new PwaIconResult(resolved.Name, files, null)
            : new PwaIconResult(resolved.Name, [], null, Missing: true);
    }

    public void RemoveAll()
    {
        try
        {
            // A job already queued or running for the choice that was just cleared must not write.
            lock (_queueGate)
            {
                _pending = null;
                _epoch++;
            }

            lock (_gate)
            {
                var root = WebRoot();
                var folder = root is null ? null : Path.Combine(root, "baryodev-pwa", "icons");
                if (folder is null || !Directory.Exists(folder)) return;

                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    if (OwnFile.IsMatch(Path.GetFileName(file))) TryDelete(file);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The PWA icon files could not be removed.");
        }
    }

    // Latest wins: one request waits behind the running one and a newer request replaces it. A
    // request equal to the running or waiting one is dropped, and a web root that could not be
    // written to is left alone for a while instead of being retried on every rebuild.
    public void RegenerateInBackground(Guid mediaKey, string? backgroundColour, Action onDone)
    {
        ParseColour(backgroundColour, out var normalised);

        lock (_queueGate)
        {
            if (UtcNow() - _writeFailedAt < WriteRetry) return;
            if (_current == (mediaKey, normalised)) return;
            if (_pending is { } waiting && (waiting.Key, waiting.Colour) == (mediaKey, normalised)) return;

            _pending = (mediaKey, normalised, onDone);
            if (_worker) return;
            _worker = true;
        }

        var stop = _lifetime?.ApplicationStopping ?? CancellationToken.None;

        // Unsafe so no ambient Umbraco scope or request context follows the work onto a pool thread.
        ThreadPool.UnsafeQueueUserWorkItem(_ => Drain(stop), null);
    }

    private void Drain(CancellationToken stop)
    {
        while (true)
        {
            (Guid Key, string Colour, Action OnDone) next;
            int epoch;
            lock (_queueGate)
            {
                if (_pending is not { } waiting || stop.IsCancellationRequested)
                {
                    _pending = null;
                    _current = null;
                    _worker = false;
                    return;
                }

                next = waiting;
                _pending = null;
                _current = (next.Key, next.Colour);
                epoch = _epoch;
            }

            try
            {
                if (Generate(next.Key, next.Colour, stop, epoch).Ok) next.OnDone();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The PWA icons could not be regenerated.");
            }
        }
    }

    private const string NoWebRoot =
        "This site has no web root folder to write the icons to. The site needs a writable wwwroot folder.";

    private PwaIconResult GenerateCore(Guid mediaKey, string? backgroundColour, CancellationToken cancel, int? epoch)
    {
        bool Cleared() => epoch is { } e && e != Volatile.Read(ref _epoch);
        const string ClearedProblem = "The icons were cleared while they were being made.";

        var root = WebRoot();
        if (root is null)
        {
            _writeFailedAt = UtcNow();
            return Fail(null, NoWebRoot);
        }

        if (Cleared()) return Fail(null, ClearedProblem);

        var folder = Path.Combine(root, "baryodev-pwa", "icons");
        SweepTemps(folder);

        var (source, usable) = Usable(mediaKey);
        var name = source.Name;
        if (usable is not null) return Fail(name, usable);

        var (bytes, problem) = Read(source);
        if (bytes is null) return Fail(name, problem!);

        if (Inspect(bytes) is { } refused) return Fail(name, refused);

        var background = ParseColour(backgroundColour, out var normalised);
        var hash = Hash(bytes, normalised);

        var rendered = new List<(PwaIconFile File, byte[] Data)>();
        try
        {
            using var image = Image.Load<Rgba32>(
                new DecoderOptions { MaxFrames = 1, SkipMetadata = true },
                new MemoryStream(bytes, writable: false));

            foreach (var spec in Specs)
            {
                cancel.ThrowIfCancellationRequested();
                var data = Render(image, spec, background);
                rendered.Add((new PwaIconFile(SrcOf(spec, hash), SizesOf(spec), "image/png", spec.Purpose), data));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "The PWA icon source could not be decoded.");
            return Fail(name, "That file could not be read as an image. It may be damaged. Export it again as a PNG.");
        }

        if (Cleared()) return Fail(name, ClearedProblem);

        try
        {
            Directory.CreateDirectory(folder);
            foreach (var (file, data) in rendered) WriteAtomically(PathOf(root, file.Src), data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The PWA icons could not be written under the web root.");
            _writeFailedAt = UtcNow();
            return Fail(name,
                "The icons could not be written. The site needs write access to its wwwroot folder, "
                + "under baryodev-pwa/icons.");
        }

        _writeFailedAt = DateTime.MinValue;
        RemoveOtherHashes(folder, hash);
        Volatile.Write(ref _resolved, new Resolved(mediaKey, source.Updated, normalised, hash, name, false));
        return new PwaIconResult(name, rendered.Select(r => r.File).ToList(), null);
    }

    private static PwaIconResult Fail(string? name, string problem) => new(name, [], problem);

    private string? WebRoot()
    {
        var root = _environment.WebRootPath;
        return string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) ? null : root;
    }

    private (PwaIconSource Source, string? Problem) Usable(Guid mediaKey)
    {
        var source = _source.Resolve(mediaKey);
        return source.Open is null || source.Problem is not null
            ? (source, source.Problem ?? "That media item has no file.")
            : (source, null);
    }

    private (byte[]? Bytes, string? Problem) Read(PwaIconSource source)
    {
        try
        {
            using var stream = source.Open!();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxFileBytes)
                {
                    return (null, "That image file is larger than 10 MB. Choose a smaller one.");
                }
            }

            return (buffer.ToArray(), null);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "The PWA icon source file could not be read.");
            return (null, "The file of that media item could not be read.");
        }
    }

    private static bool LooksLikeSvg(byte[] bytes)
    {
        var head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
        return head.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    // The checks that run before a pixel is decoded, so a small file that expands to gigabytes is
    // refused by its header alone.
    private static string? Inspect(byte[] bytes)
    {
        if (LooksLikeSvg(bytes))
        {
            return "SVG images are not supported. Export the image as a PNG at 512 by 512 or larger and choose that.";
        }

        ImageInfo? info;
        try
        {
            info = Image.Identify(new MemoryStream(bytes, writable: false));
        }
        catch (Exception)
        {
            info = null;
        }

        if (info is null || info.Metadata.DecodedImageFormat is not (PngFormat or JpegFormat or WebpFormat or GifFormat or BmpFormat))
        {
            return "That file is not a PNG, JPEG, WebP, GIF or BMP image.";
        }

        if ((long)info.Width * info.Height > MaxPixels)
        {
            return "That image is larger than 20 megapixels. Choose a smaller one.";
        }

        if (Math.Min(info.Width, info.Height) < MinSide)
        {
            return $"The image must be at least {MinSide} by {MinSide} pixels. This one is {info.Width} by {info.Height}.";
        }

        return null;
    }

    // Fitted inside the inner box, never stretched, then centred on a square canvas. The canvas is
    // transparent unless the icon is opaque.
    private static byte[] Render(Image<Rgba32> source, Spec spec, Rgba32 background)
    {
        using var canvas = new Image<Rgba32>(spec.Size, spec.Size, spec.Opaque ? background : new Rgba32(0, 0, 0, 0));
        using var artwork = source.Clone(c => c.Resize(new ResizeOptions
        {
            Size = new Size(spec.Inner, spec.Inner),
            Mode = ResizeMode.Max,
            Sampler = KnownResamplers.Lanczos3,
        }));

        var at = new Point((spec.Size - artwork.Width) / 2, (spec.Size - artwork.Height) / 2);
        canvas.Mutate(c => c.DrawImage(artwork, at, 1f));

        using var output = new MemoryStream();
        canvas.Save(output, new PngEncoder { ColorType = spec.Opaque ? PngColorType.Rgb : PngColorType.RgbWithAlpha });
        return output.ToArray();
    }

    internal static Rgba32 ParseColour(string? value, out string normalised)
    {
        var text = value?.Trim();
        if (text is null || !HexColour.IsMatch(text))
        {
            normalised = "#ffffff";
            return new Rgba32(255, 255, 255, 255);
        }

        var hex = text[1..];
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => new string(c, 2)));

        normalised = "#" + hex.ToLowerInvariant();
        return new Rgba32(
            Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex[2..4], 16),
            Convert.ToByte(hex[4..6], 16),
            255);
    }

    private static string Hash(byte[] source, string colour)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(source);
        hasher.AppendData(Encoding.UTF8.GetBytes($"\0{colour}\0{GeneratorVersion}"));
        return Convert.ToHexStringLower(hasher.GetHashAndReset())[..10];
    }

    private static string SizesOf(Spec spec) => $"{spec.Size}x{spec.Size}";

    private static string SrcOf(Spec spec, string hash) => $"/{Folder}/{spec.Stem}.{hash}.png";

    private static List<PwaIconFile> Files(string hash) =>
        Specs.Select(s => new PwaIconFile(SrcOf(s, hash), SizesOf(s), "image/png", s.Purpose)).ToList();

    private static string PathOf(string root, string src) =>
        Path.Combine(root, src.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    // A temp name in the same folder, then a move, so a half-written file is never served.
    private static void WriteAtomically(string path, byte[] data)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // Another hash can still be in use: a late job, or a second server on the same web root, may be
    // about to name it. Only files that have not been written for a while are old enough to go.
    private void RemoveOtherHashes(string folder, string hash)
    {
        var cutoff = DateTime.UtcNow - OtherHashAge;
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(file);
            if (!OwnFile.IsMatch(name) || name.Contains($".{hash}.", StringComparison.Ordinal)) continue;
            if (File.GetLastWriteTimeUtc(file) >= cutoff) continue;

            TryDelete(file);
        }
    }

    private void SweepTemps(string folder)
    {
        if (!Directory.Exists(folder)) return;

        var cutoff = DateTime.UtcNow - TempAge;
        foreach (var file in Directory.EnumerateFiles(folder, "*.tmp"))
        {
            if (OwnTemp.IsMatch(Path.GetFileName(file)) && File.GetLastWriteTimeUtc(file) < cutoff) TryDelete(file);
        }
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "A PWA icon file could not be deleted.");
        }
    }
}
