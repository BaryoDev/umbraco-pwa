using System.Net;
using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Models.Entities;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The icons from one image through the settings API and the served manifest, in the real host. The
/// source images come from <see cref="TestIconSources"/>, since a real media item with a file cannot
/// be created the same way on Umbraco 16, 17 and 18. The files are written under the fixture's
/// temporary copy of the web root, never the test site's source folder.
/// </summary>
[Collection(UmbracoCollection.Name)]
public class PwaIconsApiTests : IDisposable
{
    private readonly UmbracoSiteFixture _site;
    private readonly IPwaSettingsStore _store;
    private readonly List<Guid> _keys = [];

    public PwaIconsApiTests(UmbracoSiteFixture site)
    {
        _site = site;
        _store = site.Resolve<IPwaSettingsStore>();
        _store.Reset();
        RemoveFiles();
    }

    public void Dispose()
    {
        _store.Reset();
        foreach (var key in _keys) TestIconSources.Instance.Remove(key);
        RemoveFiles();
    }

    private string WebRoot => _site.Resolve<IWebHostEnvironment>().WebRootPath;

    private string IconFolder => Path.Combine(WebRoot, "baryodev-pwa", "icons");

    private void RemoveFiles()
    {
        ((PwaIconGenerator)_site.Resolve<IPwaIconGenerator>()).ClearWriteFailure();

        var path = Path.Combine(WebRoot, "baryodev-pwa");
        if (File.Exists(path)) File.Delete(path);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private string[] GeneratedFiles() =>
        Directory.Exists(IconFolder) ? Directory.GetFiles(IconFolder, "*.png") : [];

    private string PutForeignFile()
    {
        var foreign = Path.Combine(IconFolder, "keep.txt");
        File.WriteAllText(foreign, "mine");
        return foreign;
    }

    [Fact]
    public void The_tests_write_to_a_temporary_web_root_and_not_the_test_site_source()
    {
        Path.GetFullPath(WebRoot).ShouldStartWith(Path.GetFullPath(Path.GetTempPath()));
    }

    private Guid Source(byte[]? file = null)
    {
        var key = TestIconSources.Instance.Add(file ?? TestImages.Png(1024, 1024, TestImages.Red));
        _keys.Add(key);
        return key;
    }

    private PwaSettingsController Controller()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("example.test");
        return new PwaSettingsController(_site.Services) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static T Body<T>(IActionResult result, int status) where T : class
    {
        var objectResult = result.ShouldBeAssignableTo<ObjectResult>();
        objectResult.StatusCode.ShouldBe(status);
        return objectResult.Value.ShouldBeOfType<T>();
    }

    private PwaSettingsView Get() => Body<PwaSettingsView>(Controller().Get(), 200);

    private Task<IActionResult> Put(Guid? key, bool iconsGiven = true) =>
        Controller().Put(new PwaSettingsSaveRequest
        {
            Revision = Get().Revision,
            Manifest = new PwaManifestSettings { ThemeColor = "#123456" },
            Icons = iconsGiven ? new PwaIconsSettings { MediaKey = key } : null,
        }, CancellationToken.None);

    private async Task<string[]> ManifestIconSources()
    {
        var body = await _site.Client.GetStringAsync("/manifest.webmanifest");
        return JsonDocument.Parse(body).RootElement.GetProperty("icons").EnumerateArray()
            .Select(i => i.GetProperty("src").GetString()!)
            .ToArray();
    }

    [Fact]
    public async Task A_valid_key_returns_the_files_and_the_manifest_lists_them()
    {
        var key = Source();

        Body<PwaSettingsSaveResult>(await Put(key), 200);

        var icons = Get().Icons;
        icons.MediaKey.ShouldBe(key);
        icons.Name.ShouldBe("Test logo");
        icons.Resolved.ShouldBeTrue();
        icons.Files.Select(f => f.Purpose + " " + f.Sizes).ToArray().ShouldBe(
            new[] { "any 192x192", "any 512x512", "maskable 512x512", "apple-touch-icon 180x180" });

        var listed = await ManifestIconSources();
        listed.ShouldBe(icons.Files.Where(f => f.Purpose != "apple-touch-icon").Select(f => f.Src).ToArray());
    }

    [Fact]
    public async Task The_generated_files_are_served_as_png()
    {
        Body<PwaSettingsSaveResult>(await Put(Source()), 200);

        foreach (var file in Get().Icons.Files)
        {
            using var response = await _site.Client.GetAsync(file.Src);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        }
    }

    [Fact]
    public async Task A_null_key_clears_the_icons_and_the_configured_ones_return()
    {
        Body<PwaSettingsSaveResult>(await Put(Source()), 200);
        (await ManifestIconSources()).ShouldNotBeEmpty();

        Body<PwaSettingsSaveResult>(await Put(null), 200);

        _store.Read().Icons.ShouldBeNull();
        Get().Icons.MediaKey.ShouldBeNull();
        (await ManifestIconSources()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Leaving_icons_out_keeps_the_stored_key()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);

        Body<PwaSettingsSaveResult>(await Put(null, iconsGiven: false), 200);

        _store.Read().Icons!.MediaKey.ShouldBe(key);
        Get().Icons.Resolved.ShouldBeTrue();
        (await ManifestIconSources()).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_key_that_is_not_a_media_item_is_a_400_naming_icons_and_nothing_is_stored()
    {
        var errors = Body<PwaSettingsErrors>(await Put(Guid.NewGuid()), 400);

        errors.Errors.Select(e => e.Field).ShouldBe(new[] { "icons" });
        errors.Errors[0].Message.ShouldContain("no longer exists");
        _store.Read().Icons.ShouldBeNull();
        Directory.Exists(Path.Combine(_site.Resolve<IWebHostEnvironment>().WebRootPath, "baryodev-pwa")).ShouldBeFalse();
    }

    [Fact]
    public async Task An_image_that_is_too_small_is_a_400_naming_icons()
    {
        var errors = Body<PwaSettingsErrors>(await Put(Source(TestImages.Png(300, 300, TestImages.Red))), 400);

        errors.Errors.Single().Field.ShouldBe("icons");
        errors.Errors[0].Message.ShouldContain("at least 512 by 512");
        _store.Read().Icons.ShouldBeNull();
    }

    [Fact]
    public async Task Deleting_the_settings_clears_the_icons_and_removes_the_files()
    {
        Body<PwaSettingsSaveResult>(await Put(Source()), 200);
        GeneratedFiles().Length.ShouldBe(4);
        var foreign = PutForeignFile();

        Body<PwaSettingsRevision>(Controller().Delete(), 200);

        _store.Read().Icons.ShouldBeNull();
        Get().Icons.MediaKey.ShouldBeNull();
        (await ManifestIconSources()).ShouldBeEmpty();
        GeneratedFiles().ShouldBeEmpty();
        File.Exists(foreign).ShouldBeTrue();
    }

    [Fact]
    public async Task Clearing_the_icons_removes_the_files_and_leaves_a_foreign_file()
    {
        Body<PwaSettingsSaveResult>(await Put(Source()), 200);
        GeneratedFiles().Length.ShouldBe(4);
        var foreign = PutForeignFile();

        Body<PwaSettingsSaveResult>(await Put(null), 200);

        GeneratedFiles().ShouldBeEmpty();
        File.Exists(foreign).ShouldBeTrue();
    }

    [Fact]
    public async Task A_chosen_item_that_is_trashed_or_deleted_has_its_files_removed()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);
        var foreign = PutForeignFile();
        var watch = IsolatedWatch(new PwaOptionsChangeTokenSource());
        watch.Watch(key);
        TestIconSources.Instance.Remove(key);

        watch.Changed([new EntitySlim { Key = key }], removeFiles: true);

        GeneratedFiles().ShouldBeEmpty();
        File.Exists(foreign).ShouldBeTrue();
    }

    private PwaIconsWatch IsolatedWatch(PwaOptionsChangeTokenSource source) =>
        new(
            new PwaOptionsRebuilder(source, _site.Resolve<IHostApplicationLifetime>(), NullLogger<PwaOptionsRebuilder>.Instance),
            _site.Resolve<DistributedCache>(),
            NullLogger<PwaIconsWatch>.Instance,
            _site.Resolve<IPwaIconGenerator>());

    [Fact]
    public async Task A_saved_or_restored_chosen_item_keeps_its_files_and_another_item_changes_nothing()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);
        var source = new PwaOptionsChangeTokenSource();
        var watch = IsolatedWatch(source);
        watch.Watch(key);

        var other = source.GetChangeToken();
        watch.Changed([new EntitySlim { Key = Guid.NewGuid() }], removeFiles: true);
        other.HasChanged.ShouldBeFalse();
        GeneratedFiles().Length.ShouldBe(4);

        var watched = source.GetChangeToken();
        watch.Changed([new EntitySlim { Key = key }]);
        watched.HasChanged.ShouldBeTrue();
        GeneratedFiles().Length.ShouldBe(4);
    }

    [Fact]
    public async Task Icons_that_cannot_be_generated_after_the_save_are_a_400_and_the_key_is_cleared_again()
    {
        File.WriteAllText(Path.Combine(WebRoot, "baryodev-pwa"), "a file where the folder should be");

        var errors = Body<PwaSettingsErrors>(await Put(Source()), 400);

        errors.Errors.Single().Field.ShouldBe("icons");
        errors.Errors[0].Message.ShouldContain("could not be written");
        _store.Read().Icons.ShouldBeNull();
    }

    [Fact]
    public async Task A_new_source_image_gets_new_urls_and_the_old_files_go()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);
        var before = Get().Icons.Files.Select(f => f.Src).ToArray();
        foreach (var src in before)
        {
            File.SetLastWriteTimeUtc(Path.Combine(WebRoot, src.TrimStart('/')), DateTime.UtcNow.AddMinutes(-11));
        }

        TestIconSources.Instance.Replace(key, TestImages.Png(1024, 1024, TestImages.Blue));
        Body<PwaSettingsSaveResult>(await Put(key), 200);

        var after = Get().Icons.Files.Select(f => f.Src).ToArray();
        after.Intersect(before).ShouldBeEmpty();
        var root = _site.Resolve<IWebHostEnvironment>().WebRootPath;
        before.ShouldAllBe(src => !File.Exists(Path.Combine(root, src.TrimStart('/'))));
    }

    // Overlay

    private sealed class FixedStore(PwaStoredSettings document) : IPwaSettingsStore
    {
        public PwaStoredSettings Read(out bool read)
        {
            read = true;
            return document;
        }

        public PwaSaveResult TrySave(PwaStoredSettings d, long expectedRevision) => throw new NotSupportedException();
        public void Reset() => throw new NotSupportedException();
    }

    private PwaSettingsOverlay OverlayFor(Guid key, PwaOptionsChangeTokenSource source) =>
        new(
            new FixedStore(new PwaStoredSettings { Icons = new PwaStoredIcons { MediaKey = key } }),
            source,
            new PwaConfiguredManifest(),
            icons: _site.Resolve<IPwaIconGenerator>());

    private static PwaOptions Configured() => new()
    {
        Manifest = { Icons = [new PwaIcon { Src = "/configured-192.png", Sizes = "192x192" }] },
    };

    [Fact]
    public async Task Files_missing_on_disk_fall_back_to_the_configured_icons_and_are_then_regenerated()
    {
        var key = Source();
        var source = new PwaOptionsChangeTokenSource();
        var rebuilt = new TaskCompletionSource();
        using var subscription = Microsoft.Extensions.Primitives.ChangeToken.OnChange(
            source.GetChangeToken, () => rebuilt.TrySetResult());

        var options = Configured();
        OverlayFor(key, source).PostConfigure(null, options);

        options.Manifest.Icons.Select(i => i.Src).ToArray().ShouldBe(new[] { "/configured-192.png" });
        options.AppleTouchIconUrl.ShouldBeNull();

        (await Task.WhenAny(rebuilt.Task, Task.Delay(TimeSpan.FromSeconds(20)))).ShouldBe(rebuilt.Task);

        var again = Configured();
        OverlayFor(key, source).PostConfigure(null, again);

        again.Manifest.Icons.Select(i => i.Purpose + " " + i.Sizes).ToArray().ShouldBe(
            new[] { "any 192x192", "any 512x512", "maskable 512x512" });
        again.AppleTouchIconUrl!.ShouldStartWith("/baryodev-pwa/icons/apple-touch-icon.");
    }

    [Fact]
    public async Task A_media_item_that_is_gone_falls_back_to_the_configured_icons()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);
        TestIconSources.Instance.Remove(key);

        var options = Configured();
        OverlayFor(key, new PwaOptionsChangeTokenSource()).PostConfigure(null, options);

        options.Manifest.Icons.Select(i => i.Src).ToArray().ShouldBe(new[] { "/configured-192.png" });
        options.AppleTouchIconUrl.ShouldBeNull();
    }
}
