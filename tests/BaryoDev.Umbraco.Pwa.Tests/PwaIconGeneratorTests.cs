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

    [Fact]
    public void Files_of_earlier_hashes_are_deleted_and_unrelated_files_are_kept()
    {
        var key = _sources.Add(TestImages.Png(600, 600, TestImages.Red));
        var first = _generator.Generate(key, "#336699");
        File.WriteAllText(Path.Combine(Folder, "keep.txt"), "mine");

        _sources.Replace(key, TestImages.Png(600, 600, TestImages.Blue));
        var second = _generator.Generate(key, "#336699");

        first.Files.ShouldAllBe(f => !File.Exists(PathOf(f)));
        second.Files.ShouldAllBe(f => File.Exists(PathOf(f)));
        File.Exists(Path.Combine(Folder, "keep.txt")).ShouldBeTrue();
        Directory.GetFiles(Folder, "*.png").Length.ShouldBe(4);
        Directory.GetFiles(Folder, "*.tmp").ShouldBeEmpty();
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
