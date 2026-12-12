using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Entities;
using Umbraco.Cms.Core.Notifications;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// Icons from one media image through the settings API and the served manifest, in the real host.
/// The media lookup is a stand-in and the image pipeline is Umbraco's own.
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
    }

    public void Dispose()
    {
        _store.Reset();
        foreach (var key in _keys) TestIconSources.Instance.Remove(key);
    }

    private Guid Source(string? url = "/media/test/logo.png", string? problem = null)
    {
        var key = TestIconSources.Instance.Add(url, problem: problem);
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

    private async Task<JsonElement[]> ManifestIcons()
    {
        var body = await _site.Client.GetStringAsync("/manifest.webmanifest");
        return JsonDocument.Parse(body).RootElement.GetProperty("icons").EnumerateArray()
            .Select(i => i.Clone())
            .ToArray();
    }

    private static string Text(JsonElement icon, string name) =>
        icon.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    [Fact]
    public async Task A_valid_key_lists_two_png_icons_then_the_configured_maskable_icon()
    {
        var key = Source();

        Body<PwaSettingsSaveResult>(await Put(key), 200);

        var icons = await ManifestIcons();
        icons.Select(i => Text(i, "sizes")).ShouldBe(new[] { "192x192", "512x512", "512x512" });
        icons.Take(2).ShouldAllBe(i => Text(i, "type") == "image/png");
        icons.Take(2).ShouldAllBe(i => Text(i, "src").StartsWith("/media/test/logo.png?"));
        Text(icons[0], "src").ShouldContain("width=192");
        Text(icons[1], "src").ShouldContain("width=512");
        Text(icons[0], "src").ShouldContain("format=png");
        Text(icons[2], "purpose").ShouldContain("maskable");
        Text(icons[2], "src").ShouldBe("/icon-512.png");
    }

    [Fact]
    public async Task The_settings_view_lists_the_icons_and_the_apple_touch_icon()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);

        var icons = Get().Icons;

        icons.MediaKey.ShouldBe(key);
        icons.Name.ShouldBe("Test logo");
        icons.Resolved.ShouldBeTrue();
        icons.Problem.ShouldBeNull();
        icons.Files.Select(f => f.Purpose + " " + f.Sizes).ShouldBe(
            new[] { "any 192x192", "any 512x512", "apple-touch-icon 180x180" });
        icons.Files.ShouldAllBe(f => f.Type == "image/png");
        icons.Files[2].Src.ShouldContain("width=180");
    }

    [Fact]
    public async Task A_null_key_clears_the_icons_and_the_configured_ones_return()
    {
        Body<PwaSettingsSaveResult>(await Put(Source()), 200);

        Body<PwaSettingsSaveResult>(await Put(null), 200);

        _store.Read().Icons.ShouldBeNull();
        Get().Icons.MediaKey.ShouldBeNull();
        (await ManifestIcons()).Select(i => Text(i, "src")).ShouldBe(
            new[] { "/icon-192.png", "/icon-512.png", "/icon-512.png" });
    }

    [Fact]
    public async Task Leaving_icons_out_keeps_the_stored_key()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);

        Body<PwaSettingsSaveResult>(await Put(null, iconsGiven: false), 200);

        _store.Read().Icons!.MediaKey.ShouldBe(key);
        Get().Icons.Resolved.ShouldBeTrue();
        (await ManifestIcons()).ShouldContain(i => Text(i, "src").StartsWith("/media/test/logo.png?"));
    }

    [Fact]
    public async Task A_key_that_is_not_a_media_item_is_a_400_naming_icons()
    {
        var errors = Body<PwaSettingsErrors>(await Put(Guid.NewGuid()), 400);

        errors.Errors.Select(e => e.Field).ShouldBe(new[] { "icons" });
        _store.Read().Icons.ShouldBeNull();
    }

    [Fact]
    public async Task A_trashed_item_is_a_400_naming_icons()
    {
        var key = Source(problem: "That media item is in the recycle bin.");

        var errors = Body<PwaSettingsErrors>(await Put(key), 400);

        errors.Errors.Single().Field.ShouldBe("icons");
        errors.Errors[0].Message.ShouldContain("recycle bin");
        _store.Read().Icons.ShouldBeNull();
    }

    [Fact]
    public async Task An_svg_is_a_400_naming_icons_and_asking_for_a_png()
    {
        var errors = Body<PwaSettingsErrors>(await Put(Source("/media/test/logo.svg")), 400);

        errors.Errors.Single().Field.ShouldBe("icons");
        errors.Errors[0].Message.ShouldContain("PNG");
        _store.Read().Icons.ShouldBeNull();
    }

    [Fact]
    public async Task An_item_without_a_file_is_a_400_naming_icons()
    {
        var key = Source(url: null, problem: "That media item has no image file.");

        var errors = Body<PwaSettingsErrors>(await Put(key), 400);

        errors.Errors.Single().Field.ShouldBe("icons");
        errors.Errors[0].Message.ShouldContain("no image file");
    }

    [Fact]
    public async Task A_file_that_is_not_an_image_is_a_400_naming_icons()
    {
        var errors = Body<PwaSettingsErrors>(await Put(Source("/media/test/brochure.pdf")), 400);

        errors.Errors.Single().Field.ShouldBe("icons");
    }

    [Theory]
    [InlineData("/media/test/logo.jpg")]
    [InlineData("/media/test/logo.JPEG")]
    [InlineData("/media/test/logo.webp")]
    [InlineData("/media/test/logo.gif")]
    public async Task Other_raster_images_are_accepted(string url)
    {
        Body<PwaSettingsSaveResult>(await Put(Source(url)), 200);

        Get().Icons.Resolved.ShouldBeTrue();
    }

    [Fact]
    public async Task Deleting_the_settings_clears_the_icons()
    {
        Body<PwaSettingsSaveResult>(await Put(Source()), 200);

        Body<PwaSettingsRevision>(Controller().Delete(), 200);

        _store.Read().Icons.ShouldBeNull();
        Get().Icons.MediaKey.ShouldBeNull();
        (await ManifestIcons()).ShouldAllBe(i => !Text(i, "src").Contains('?'));
    }

    [Fact]
    public async Task A_stored_item_that_is_gone_leaves_the_configured_icons_and_says_why()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);

        TestIconSources.Instance.Remove(key);
        _site.Resolve<IPwaIconResolver>().Forget();
        _site.Resolve<PwaOptionsChangeTokenSource>().Fire();

        var view = Get().Icons;
        view.Resolved.ShouldBeFalse();
        view.Problem.ShouldContain("no longer exists");
        view.Files.ShouldBeEmpty();
        (await ManifestIcons()).Select(i => Text(i, "src")).ShouldBe(
            new[] { "/icon-192.png", "/icon-512.png", "/icon-512.png" });
    }

    [Fact]
    public async Task The_cache_buster_changes_when_the_update_date_changes()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);
        var before = Get().Icons.Files[0].Src;

        TestIconSources.Instance.Replace(key, "/media/test/logo.png");
        Body<PwaSettingsSaveResult>(await Put(key), 200);
        var after = Get().Icons.Files[0].Src;

        after.ShouldNotBe(before);
        after.Split('?')[0].ShouldBe(before.Split('?')[0]);
    }

    [Fact]
    public void The_same_update_date_gives_the_same_cache_buster()
    {
        var date = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        PwaIconResolver.Stamp(date).ShouldBe(PwaIconResolver.Stamp(date));
        PwaIconResolver.Stamp(date).ShouldNotBe(PwaIconResolver.Stamp(date.AddSeconds(1)));
        PwaIconResolver.Stamp(date).Length.ShouldBe(8);
    }

    private PwaIconsWatch IsolatedWatch(PwaOptionsChangeTokenSource source) =>
        new(
            new PwaOptionsRebuilder(source, _site.Resolve<IHostApplicationLifetime>(), NullLogger<PwaOptionsRebuilder>.Instance),
            _site.Resolve<DistributedCache>(),
            NullLogger<PwaIconsWatch>.Instance,
            _site.Resolve<IPwaIconResolver>());

    [Fact]
    public void A_notification_for_the_watched_item_rebuilds_the_options_and_another_item_does_not()
    {
        var key = Source();
        var source = new PwaOptionsChangeTokenSource();
        var watch = IsolatedWatch(source);
        watch.Watch(key);

        var other = source.GetChangeToken();
        watch.Changed([new EntitySlim { Key = Guid.NewGuid() }]);
        other.HasChanged.ShouldBeFalse();

        var watched = source.GetChangeToken();
        watch.Changed([new EntitySlim { Key = key }]);
        watched.HasChanged.ShouldBeTrue();
    }

    [Fact]
    public async Task A_notification_for_the_watched_item_drops_the_remembered_icons()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);
        var resolver = _site.Resolve<IPwaIconResolver>();
        var before = resolver.Resolve(key).Files[0].Src;

        TestIconSources.Instance.Replace(key, "/media/test/logo.png");
        resolver.Resolve(key).Files[0].Src.ShouldBe(before);

        var watch = IsolatedWatch(new PwaOptionsChangeTokenSource());
        watch.Watch(key);
        watch.Changed([new EntitySlim { Key = key }]);

        resolver.Resolve(key).Files[0].Src.ShouldNotBe(before);
    }

    [Fact]
    public void Resolving_twice_asks_the_media_lookup_once()
    {
        var key = Source();
        var counting = new CountingSources(TestIconSources.Instance);
        var resolver = new PwaIconResolver(
            counting,
            _site.Resolve<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<PwaIconResolver>.Instance);

        resolver.Resolve(key).Ok.ShouldBeTrue();
        resolver.Resolve(key).Ok.ShouldBeTrue();
        counting.Calls.ShouldBe(1);

        resolver.Forget();
        resolver.Resolve(key).Ok.ShouldBeTrue();
        counting.Calls.ShouldBe(2);
    }

    [Fact]
    public void A_notification_for_a_folder_above_the_watched_item_rebuilds_the_options()
    {
        var source = new PwaOptionsChangeTokenSource();
        var watch = IsolatedWatch(source);
        watch.Watch(Source(), [-1, 20, 30]);

        var unrelated = source.GetChangeToken();
        watch.Changed([new EntitySlim { Key = Guid.NewGuid(), Id = 99 }]);
        unrelated.HasChanged.ShouldBeFalse();

        var folder = source.GetChangeToken();
        watch.Changed([new EntitySlim { Key = Guid.NewGuid(), Id = 20 }]);
        folder.HasChanged.ShouldBeTrue();
    }

    [Fact]
    public void The_four_media_notifications_have_the_icons_handler_registered()
    {
        _site.Services.GetServices<INotificationHandler<MediaSavedNotification>>().ShouldContain(h => h is PwaIconsHandler);
        _site.Services.GetServices<INotificationHandler<MediaMovedNotification>>().ShouldContain(h => h is PwaIconsHandler);
        _site.Services.GetServices<INotificationHandler<MediaMovedToRecycleBinNotification>>().ShouldContain(h => h is PwaIconsHandler);
        _site.Services.GetServices<INotificationHandler<MediaDeletedNotification>>().ShouldContain(h => h is PwaIconsHandler);
    }

    [Fact]
    public void A_remembered_answer_expires_after_five_minutes()
    {
        var key = Source();
        var counting = new CountingSources(TestIconSources.Instance);
        var clock = new FakeClock();
        var resolver = new PwaIconResolver(
            counting,
            _site.Resolve<IServiceScopeFactory>(),
            NullLogger<PwaIconResolver>.Instance,
            clock);

        resolver.Resolve(key);
        clock.Now += TimeSpan.FromMinutes(4);
        resolver.Resolve(key);
        counting.Calls.ShouldBe(1);

        clock.Now += TimeSpan.FromMinutes(2);
        resolver.Resolve(key);
        counting.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task The_second_rebuild_runs_the_step_before_it()
    {
        var done = new TaskCompletionSource();
        var rebuilder = new PwaOptionsRebuilder(
            new PwaOptionsChangeTokenSource(),
            _site.Resolve<IHostApplicationLifetime>(),
            NullLogger<PwaOptionsRebuilder>.Instance);

        rebuilder.RebuildNowAndAgain(() => done.TrySetResult());

        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task A_trashed_item_has_no_name_in_the_settings_view()
    {
        var key = Source();
        Body<PwaSettingsSaveResult>(await Put(key), 200);

        TestIconSources.Instance.Replace(key, "/media/test/logo.png", problem: "That media item is in the recycle bin.");
        _site.Resolve<IPwaIconResolver>().Forget();

        var view = Get().Icons;
        view.Resolved.ShouldBeFalse();
        view.Name.ShouldBeNull();
    }

    [Fact]
    public void A_plain_string_is_the_file_path()
    {
        PwaMediaIconSource.FilePath("/media/abc/logo.png").ShouldBe("/media/abc/logo.png");
    }

    [Fact]
    public void Image_cropper_json_gives_its_src()
    {
        PwaMediaIconSource.FilePath("""{"src":"/media/abc/logo.png","crops":[]}""").ShouldBe("/media/abc/logo.png");
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"src":5}""")]
    [InlineData("""{"other":"x"}""")]
    public void Malformed_or_srcless_json_gives_no_path_and_does_not_throw(string value)
    {
        PwaMediaIconSource.FilePath(value).ShouldBeNull();
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingSources(IPwaIconSourceResolver inner) : IPwaIconSourceResolver
    {
        public int Calls { get; private set; }

        public PwaIconSource Resolve(Guid mediaKey)
        {
            Calls++;
            return inner.Resolve(mediaKey);
        }
    }
}
