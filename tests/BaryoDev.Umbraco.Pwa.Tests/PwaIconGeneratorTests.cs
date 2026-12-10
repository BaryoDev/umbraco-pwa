using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The icon generator against a stand-in source and a throwaway web root. Which file a media item
/// has is the media lookup's concern and is not tested here.
/// </summary>
public sealed class PwaIconGeneratorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pwa-icons-" + Guid.NewGuid().ToString("N"));
    private readonly TestIconSources _sources = new();
    private readonly PwaIconGenerator _generator;

    public PwaIconGeneratorTests()
    {
        Directory.CreateDirectory(_root);
        _generator = new PwaIconGenerator(_sources, new StubWebHost(_root), NullLogger<PwaIconGenerator>.Instance);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder => Path.Combine(_root, "baryodev-pwa", "icons");

    private string PathOf(PwaIconFile file) =>
        Path.Combine(_root, file.Src.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private static PwaIconFile Purpose(PwaIconResult result, string purpose, string sizes) =>
        result.Files.Single(f => f.Purpose == purpose && f.Sizes == sizes);

    private Image<Rgba32> Load(PwaIconFile file) => Image.Load<Rgba32>(PathOf(file));

    private PwaIconResult Make(byte[] source, string colour = "#336699") =>
        _generator.Generate(_sources.Add(source), colour);

    private void NothingWasWritten() =>
        Directory.Exists(Path.Combine(_root, "baryodev-pwa")).ShouldBeFalse();

    [Fact]
    public void A_good_source_makes_the_four_files_at_the_right_pixel_sizes()
    {
        var result = Make(TestImages.Png(1024, 1024, TestImages.Red));

        result.Ok.ShouldBeTrue(result.Problem);
        result.Files.Select(f => f.Purpose + " " + f.Sizes).ToArray().ShouldBe(
            new[] { "any 192x192", "any 512x512", "maskable 512x512", "apple-touch-icon 180x180" });

        foreach (var file in result.Files)
        {
            file.Type.ShouldBe("image/png");
            file.Src.ShouldStartWith("/baryodev-pwa/icons/");
            using var image = Load(file);
            var side = int.Parse(file.Sizes.Split('x')[0]);
            (image.Width, image.Height).ShouldBe((side, side));
        }
    }

    [Fact]
    public void The_maskable_icon_has_the_background_at_the_corners_and_artwork_only_in_the_middle_80_percent()
    {
        var background = new Rgba32(0x33, 0x66, 0x99, 255);
        var result = Make(TestImages.Png(800, 800, TestImages.Red), "#336699");

        using var image = Load(Purpose(result, "maskable", "512x512"));

        foreach (var (x, y) in new[] { (0, 0), (511, 0), (0, 511), (511, 511) })
        {
            image[x, y].ShouldBe(background);
        }

        // 80 percent of 512 is 409.6, so the band 0 to 51 and 461 to 511 is outside the artwork.
        for (var y = 0; y < 512; y++)
        {
            for (var x = 0; x < 512; x++)
            {
                var outside = x < 51 || x > 461 || y < 51 || y > 461;
                if (outside) image[x, y].ShouldBe(background);
                image[x, y].A.ShouldBe((byte)255);
            }
        }

        TestImages.ShouldBeNear(image[256, 256], TestImages.Red);
        TestImages.ShouldBeNear(image[60, 256], TestImages.Red);
    }

    [Fact]
    public void The_any_icons_keep_transparency_and_the_opaque_ones_have_none()
    {
        var result = Make(TestImages.Png(700, 700, TestImages.Clear), "#336699");

        foreach (var (purpose, sizes) in new[] { ("any", "192x192"), ("any", "512x512") })
        {
            using var image = Load(Purpose(result, purpose, sizes));
            image[0, 0].A.ShouldBe((byte)0);
            image[image.Width / 2, image.Height / 2].A.ShouldBe((byte)0);
        }

        foreach (var (purpose, sizes) in new[] { ("maskable", "512x512"), ("apple-touch-icon", "180x180") })
        {
            using var image = Load(Purpose(result, purpose, sizes));
            image[0, 0].ShouldBe(new Rgba32(0x33, 0x66, 0x99, 255));
            image[image.Width / 2, image.Height / 2].A.ShouldBe((byte)255);
        }
    }

    [Fact]
    public void A_wide_source_is_padded_to_a_square_and_not_stretched()
    {
        var result = Make(TestImages.Png(1200, 600, TestImages.Red));

        using var any = Load(Purpose(result, "any", "512x512"));
        any[256, 120].A.ShouldBe((byte)0);
        TestImages.ShouldBeNear(any[256, 140], TestImages.Red);
        TestImages.ShouldBeNear(any[256, 380], TestImages.Red);
        any[256, 392].A.ShouldBe((byte)0);

        using var apple = Load(Purpose(result, "apple-touch-icon", "180x180"));
        apple[90, 20].ShouldBe(new Rgba32(0x33, 0x66, 0x99, 255));
        TestImages.ShouldBeNear(apple[90, 90], TestImages.Red);
    }

    [Fact]
    public void A_source_under_512_on_the_short_side_is_refused_and_nothing_is_written()
    {
        var result = Make(TestImages.Png(900, 400, TestImages.Red));

        result.Ok.ShouldBeFalse();
        result.Problem.ShouldContain("at least 512 by 512");
        result.Files.ShouldBeEmpty();
        NothingWasWritten();
    }

    [Fact]
    public void A_source_over_20_megapixels_is_refused_before_it_is_decoded()
    {
        var result = Make(TestImages.Png(5001, 4001, TestImages.Red));

        result.Ok.ShouldBeFalse();
        result.Problem.ShouldContain("20 megapixels");
        NothingWasWritten();
    }

    [Fact]
    public void A_file_over_10_MB_is_refused_and_nothing_is_written()
    {
        var result = Make(new byte[11 * 1024 * 1024]);

        result.Ok.ShouldBeFalse();
        result.Problem.ShouldContain("10 MB");
        NothingWasWritten();
    }

    [Fact]
    public void An_SVG_is_refused_with_a_message_to_export_a_PNG()
    {
        var svg = System.Text.Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\"?><svg xmlns=\"http://www.w3.org/2000/svg\" width=\"600\" height=\"600\"></svg>");

        var result = Make(svg);

        result.Ok.ShouldBeFalse();
        result.Problem.ShouldContain("SVG");
        result.Problem.ShouldContain("PNG");
        NothingWasWritten();
    }

    [Fact]
    public void A_corrupt_file_is_refused_with_a_message_and_nothing_is_written()
    {
        var garbage = new byte[4000];
        new Random(7).NextBytes(garbage);

        var truncated = TestImages.Png(800, 800, TestImages.Red);
        Array.Resize(ref truncated, truncated.Length / 2);

        foreach (var file in new[] { garbage, truncated })
        {
            var result = Make(file);

            result.Ok.ShouldBeFalse();
            result.Problem.ShouldNotBeNullOrWhiteSpace();
            NothingWasWritten();
        }
    }

    [Fact]
    public void A_media_item_that_is_gone_is_refused_with_its_reason()
    {
        var result = _generator.Generate(Guid.NewGuid(), "#ffffff");

        result.Ok.ShouldBeFalse();
        result.Problem.ShouldContain("no longer exists");
        NothingWasWritten();
    }

    [Fact]
    public void A_missing_web_root_fails_with_a_clear_problem_and_writes_nothing()
    {
        var generator = new PwaIconGenerator(_sources, new StubWebHost(null), NullLogger<PwaIconGenerator>.Instance);
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));

        var result = generator.Generate(key, "#ffffff");

        result.Ok.ShouldBeFalse();
        result.Problem.ShouldContain("web root");
        NothingWasWritten();
    }

    [Fact]
    public void File_names_change_when_the_source_bytes_change_and_not_otherwise()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var first = _generator.Generate(key, "#336699");
        var again = _generator.Generate(key, "#336699");

        _sources.Replace(key, TestImages.Png(600, 600, TestImages.Blue));
        var changed = _generator.Generate(key, "#336699");

        again.Files.Select(f => f.Src).ShouldBe(first.Files.Select(f => f.Src));
        changed.Ok.ShouldBeTrue(changed.Problem);
        changed.Files.Select(f => f.Src).ShouldNotContain(first.Files[0].Src);
        changed.Files.Select(f => f.Src).Intersect(first.Files.Select(f => f.Src)).ShouldBeEmpty();
    }

    [Fact]
    public void File_names_change_when_the_background_colour_changes()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));

        var one = _generator.Generate(key, "#336699");
        var two = _generator.Generate(key, "#996633");

        two.Files.Select(f => f.Src).Intersect(one.Files.Select(f => f.Src)).ShouldBeEmpty();
    }

    private void Age(PwaIconResult result, TimeSpan age)
    {
        foreach (var file in result.Files) File.SetLastWriteTimeUtc(PathOf(file), DateTime.UtcNow - age);
    }

    [Fact]
    public void Files_of_an_earlier_hash_older_than_10_minutes_are_deleted_and_unrelated_files_are_kept()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var first = _generator.Generate(key, "#336699");
        File.WriteAllText(Path.Combine(Folder, "keep.txt"), "mine");
        Age(first, TimeSpan.FromMinutes(11));

        _sources.Replace(key, TestImages.Png(600, 600, TestImages.Blue));
        var second = _generator.Generate(key, "#336699");

        first.Files.ShouldAllBe(f => !File.Exists(PathOf(f)));
        second.Files.ShouldAllBe(f => File.Exists(PathOf(f)));
        File.Exists(Path.Combine(Folder, "keep.txt")).ShouldBeTrue();
        Directory.GetFiles(Folder, "*.png").Length.ShouldBe(4);
        Directory.GetFiles(Folder, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public void Files_of_an_earlier_hash_younger_than_10_minutes_are_kept()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var first = _generator.Generate(key, "#336699");
        Age(first, TimeSpan.FromMinutes(9));

        _sources.Replace(key, TestImages.Png(600, 600, TestImages.Blue));
        var second = _generator.Generate(key, "#336699");

        first.Files.ShouldAllBe(f => File.Exists(PathOf(f)));
        second.Files.ShouldAllBe(f => File.Exists(PathOf(f)));
    }

    [Fact]
    public void A_late_job_for_an_older_choice_does_not_delete_the_current_files()
    {
        var old = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var current = _sources.Add(TestImages.Png(600, 600, TestImages.Blue));

        var first = _generator.Generate(old, "#336699");
        var second = _generator.Generate(current, "#336699");
        Age(first, TimeSpan.FromMinutes(30));
        _generator.Generate(old, "#336699");

        second.Files.ShouldAllBe(f => File.Exists(PathOf(f)));
    }

    [Fact]
    public void RemoveAll_deletes_the_generated_files_and_leaves_a_foreign_file_alone()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var made = _generator.Generate(key, "#336699");
        File.WriteAllText(Path.Combine(Folder, "keep.txt"), "mine");
        File.WriteAllText(Path.Combine(Folder, "icon-192.png"), "not a hashed name");

        _generator.RemoveAll();

        made.Files.ShouldAllBe(f => !File.Exists(PathOf(f)));
        File.Exists(Path.Combine(Folder, "keep.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(Folder, "icon-192.png")).ShouldBeTrue();
    }

    [Fact]
    public void Temp_files_of_this_package_older_than_an_hour_are_swept_when_a_generation_starts()
    {
        Directory.CreateDirectory(Folder);
        var stale = Path.Combine(Folder, "icon-192.0123456789.png." + new string('a', 32) + ".tmp");
        var young = Path.Combine(Folder, "icon-512.0123456789.png." + new string('b', 32) + ".tmp");
        var foreign = Path.Combine(Folder, "other.tmp");
        foreach (var path in new[] { stale, young, foreign }) File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddHours(-2));

        Make(TestImages.Png(600, 600, TestImages.Red)).Ok.ShouldBeTrue();

        File.Exists(stale).ShouldBeFalse();
        File.Exists(young).ShouldBeTrue();
        File.Exists(foreign).ShouldBeTrue();
    }

    [Fact]
    public void A_GIF_is_decoded_from_its_first_frame_only()
    {
        using var gif = new Image<Rgba32>(600, 600, TestImages.Red);
        using (var second = new Image<Rgba32>(600, 600, TestImages.Blue))
        {
            gif.Frames.AddFrame(second.Frames.RootFrame);
        }

        using var stream = new MemoryStream();
        gif.SaveAsGif(stream);

        var result = Make(stream.ToArray());

        result.Ok.ShouldBeTrue(result.Problem);
        using var any = Load(Purpose(result, "any", "512x512"));
        TestImages.ShouldBeNear(any[256, 256], TestImages.Red);
    }

    [Fact]
    public void A_format_outside_the_whitelist_is_refused_even_though_it_decodes()
    {
        using var image = new Image<Rgba32>(600, 600, TestImages.Red);
        using var stream = new MemoryStream();
        image.SaveAsTiff(stream);

        var result = Make(stream.ToArray());

        result.Ok.ShouldBeFalse();
        result.Problem.ShouldContain("not a PNG, JPEG, WebP, GIF or BMP");
        NothingWasWritten();
    }

    [Fact]
    public void Validate_checks_the_source_and_writes_nothing()
    {
        var good = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var small = _sources.Add(TestImages.Png(100, 100, TestImages.Red));

        _generator.Validate(good).Ok.ShouldBeTrue();
        _generator.Validate(small).Problem.ShouldContain("at least 512 by 512");
        _generator.Validate(Guid.NewGuid()).Problem.ShouldContain("no longer exists");
        NothingWasWritten();
    }

    [Fact]
    public void Find_reuses_its_answer_without_opening_the_source_until_it_is_told_to_forget()
    {
        var counting = new CountingSources(TestImages.Png(600, 600, TestImages.Red));
        var generator = new PwaIconGenerator(counting, new StubWebHost(_root), NullLogger<PwaIconGenerator>.Instance);

        generator.Find(counting.Key, "#336699").Missing.ShouldBeTrue();
        generator.Find(counting.Key, "#336699").Missing.ShouldBeTrue();
        counting.Resolves.ShouldBe(1);
        counting.Opens.ShouldBe(1);

        generator.Forget();
        generator.Find(counting.Key, "#336699");
        counting.Resolves.ShouldBe(2);
        counting.Opens.ShouldBe(1);

        counting.Updated = counting.Updated.AddMinutes(1);
        generator.Forget();
        generator.Find(counting.Key, "#336699");
        counting.Opens.ShouldBe(2);

        generator.Find(counting.Key, "#996633");
        counting.Opens.ShouldBe(3);
    }

    [Fact]
    public async Task Two_rapid_background_requests_for_the_same_choice_generate_once()
    {
        var counting = new CountingSources(TestImages.Png(600, 600, TestImages.Red)) { Hold = new ManualResetEventSlim() };
        var generator = new PwaIconGenerator(counting, new StubWebHost(_root), NullLogger<PwaIconGenerator>.Instance);
        var done = new TaskCompletionSource();

        generator.RegenerateInBackground(counting.Key, "#336699", () => done.TrySetResult());
        counting.Entered.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        generator.RegenerateInBackground(counting.Key, "#336699", () => done.TrySetResult());
        counting.Hold.Set();

        (await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(20)))).ShouldBe(done.Task);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        counting.Resolves.ShouldBe(1);
    }

    [Fact]
    public async Task A_web_root_that_cannot_be_written_is_retried_at_most_once_per_5_minutes()
    {
        File.WriteAllText(Path.Combine(_root, "baryodev-pwa"), "a file where the folder should be");
        var counting = new CountingSources(TestImages.Png(600, 600, TestImages.Red));
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var generator = new PwaIconGenerator(counting, new StubWebHost(_root), NullLogger<PwaIconGenerator>.Instance)
        {
            UtcNow = () => now,
        };

        generator.Generate(counting.Key, "#336699").Problem.ShouldContain("could not be written");
        var after = counting.Resolves;

        generator.RegenerateInBackground(counting.Key, "#336699", () => { });
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        counting.Resolves.ShouldBe(after);

        now = now.AddMinutes(6);
        generator.RegenerateInBackground(counting.Key, "#336699", () => { });
        for (var i = 0; i < 100 && counting.Resolves == after; i++) await Task.Delay(100);
        counting.Resolves.ShouldBeGreaterThan(after);
    }

    private sealed class CountingSources(byte[] file) : IPwaIconSourceResolver
    {
        private int _resolves;
        private int _opens;

        public Guid Key { get; } = Guid.NewGuid();
        public DateTime Updated { get; set; } = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public ManualResetEventSlim? Hold { get; init; }
        public ManualResetEventSlim Entered { get; } = new();
        public int Resolves => Volatile.Read(ref _resolves);
        public int Opens => Volatile.Read(ref _opens);

        public PwaIconSource Resolve(Guid mediaKey)
        {
            Interlocked.Increment(ref _resolves);
            Entered.Set();
            Hold?.Wait(TimeSpan.FromSeconds(20));
            return new PwaIconSource("Counted", null, () =>
            {
                Interlocked.Increment(ref _opens);
                return new MemoryStream(file, writable: false);
            }, Updated);
        }
    }

    [Fact]
    public void A_refused_source_leaves_the_earlier_files_in_place()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var good = _generator.Generate(key, "#336699");

        _sources.Replace(key, TestImages.Png(100, 100, TestImages.Red));
        _generator.Generate(key, "#336699").Ok.ShouldBeFalse();

        good.Files.ShouldAllBe(f => File.Exists(PathOf(f)));
    }

    [Fact]
    public void Find_names_the_files_only_while_all_of_them_are_on_disk()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));

        _generator.Find(key, "#336699").Missing.ShouldBeTrue();

        var made = _generator.Generate(key, "#336699");
        var found = _generator.Find(key, "#336699");
        found.Ok.ShouldBeTrue();
        found.Files.Select(f => f.Src).ShouldBe(made.Files.Select(f => f.Src));

        File.Delete(PathOf(made.Files[2]));
        var lost = _generator.Find(key, "#336699");
        lost.Missing.ShouldBeTrue();
        lost.Files.ShouldBeEmpty();
    }

    [Fact]
    public void Find_reports_a_source_that_cannot_be_used_instead_of_missing_files()
    {
        var found = _generator.Find(Guid.NewGuid(), "#336699");

        found.Missing.ShouldBeFalse();
        found.Problem.ShouldNotBeNull();
    }
}
