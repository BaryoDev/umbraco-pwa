using System.Net;
using System.Reflection;
using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The three files a site owner never writes. If any of these is wrong the site silently stops
/// being installable, with no error anywhere to notice.
/// </summary>
[Collection(UmbracoCollection.Name)]
public class GeneratedAssetTests
{
    private readonly UmbracoSiteFixture _site;

    public GeneratedAssetTests(UmbracoSiteFixture site) => _site = site;

    /// <summary>
    /// A generator built straight from options, for the cases the hosted site cannot show. The
    /// test host runs at a domain root, so anything about a path base is invisible through it.
    /// </summary>
    private static PwaAssetGenerator Generator(Action<PwaOptions>? configure = null)
    {
        var options = new PwaOptions();
        configure?.Invoke(options);
        return new PwaAssetGenerator(new StaticOptionsMonitor(options));
    }

    private sealed class StaticOptionsMonitor(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;

        public PwaOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }

    private static string WorkerWith(params string[] imports) =>
        Generator(o => o.ServiceWorker.ImportScripts = [.. imports]).ServiceWorker();

    [Fact]
    public void One_import_is_the_first_line_of_the_worker()
    {
        var worker = WorkerWith("/App_Plugins/BaryoDev.PostAlerts/push-sw.js");

        worker.ShouldStartWith("importScripts(\"/App_Plugins/BaryoDev.PostAlerts/push-sw.js\");\n");
    }

    [Fact]
    public void Two_imports_share_one_call_in_order()
    {
        var worker = WorkerWith("/a.js", "/b.js");

        worker.ShouldStartWith("importScripts(\"/a.js\", \"/b.js\");\n");
    }

    [Fact]
    public void No_imports_emits_no_importScripts()
    {
        Generator().ServiceWorker().ShouldNotContain("importScripts");
    }

    [Theory]
    [InlineData("https://evil.example/x.js")]
    [InlineData("//x")]
    [InlineData("//evil.example/x.js")]
    [InlineData("x.js")]
    [InlineData("")]
    [InlineData("/a\"b.js")]
    [InlineData("/a\\b.js")]
    [InlineData("/a b.js")]
    public void Invalid_imports_are_dropped(string bad)
    {
        var worker = WorkerWith(bad, "/ok.js");

        worker.ShouldStartWith("importScripts(\"/ok.js\");\n");
        worker.ShouldNotContain(bad.Length == 0 ? "importScripts(\"\"" : bad);
    }

    [Fact]
    public void Only_invalid_imports_emit_nothing()
    {
        WorkerWith("//x", "x.js").ShouldNotContain("importScripts");
    }

    [Fact]
    public void Script_breaking_characters_in_an_import_are_escaped()
    {
        var worker = WorkerWith("/a&b<c>'d.js");

        var line = worker.Split('\n')[0];
        line.ShouldBe("importScripts(" + JsonSerializer.Serialize("/a&b<c>'d.js") + ");");
        line.ShouldNotContain("<");
        line.ShouldNotContain("'");
    }

    [Fact]
    public void Changing_the_import_list_changes_the_worker()
    {
        var none = Generator().ServiceWorker();
        var one = WorkerWith("/a.js");
        var other = WorkerWith("/b.js");

        one.ShouldNotBe(none);
        other.ShouldNotBe(one);
    }

    [Theory]
    [InlineData("/manifest.webmanifest", "application/manifest+json")]
    [InlineData("/sw.js", "text/javascript")]
    [InlineData("/baryodev-pwa.js", "text/javascript")]
    public async Task Each_asset_is_served_with_the_right_content_type(string path, string contentType)
    {
        var response = await _site.Client.GetAsync(path);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.ShouldBe(contentType);
    }

    [Fact]
    public async Task The_service_worker_is_served_from_the_root()
    {
        // Not a preference. A service worker only controls pages at or below its own URL, so one
        // served from /App_Plugins/... would control nothing at all.
        var atRoot = await _site.Client.GetAsync("/sw.js");
        var underPlugins = await _site.Client.GetAsync("/App_Plugins/BaryoDev.Pwa/sw.js");

        atRoot.StatusCode.ShouldBe(HttpStatusCode.OK);
        underPlugins.StatusCode.ShouldNotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_service_worker_is_never_cached()
    {
        // A cached worker is how a site gets stuck on a broken build: the old worker keeps
        // serving the old shell, and no deploy can dislodge it.
        var response = await _site.Client.GetAsync("/sw.js");

        var cacheControl = response.Headers.CacheControl;
        cacheControl.ShouldNotBeNull();
        cacheControl!.NoStore.ShouldBeTrue();
    }

    [Fact]
    public async Task The_service_worker_never_caches_the_backoffice()
    {
        // A cached backoffice is a stale editing experience, and on a shared machine it is a way
        // to serve one editor's data to another.
        var source = await _site.Client.GetStringAsync("/sw.js");

        source.ShouldContain("/umbraco/");
        source.ShouldContain("SKIP.some");
    }

    [Fact]
    public async Task The_service_worker_reflects_configuration()
    {
        var source = await _site.Client.GetStringAsync("/sw.js");

        source.ShouldContain("\"fixture-shell-test1\"");
        source.ShouldContain("\"fixture-api-test1\"");
    }

    [Fact]
    public async Task The_manifest_is_valid_json_carrying_the_configured_identity()
    {
        var json = await _site.Client.GetStringAsync("/manifest.webmanifest");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.GetProperty("name").GetString().ShouldBe("Fixture Site");
        root.GetProperty("short_name").GetString().ShouldBe("Fixture");
        root.GetProperty("display").GetString().ShouldBe("standalone");
        root.GetProperty("start_url").GetString().ShouldBe("/");

        // No launch_handler unless a site asks for one, so upgrading does not change how an
        // already-installed app launches.
        root.TryGetProperty("launch_handler", out _).ShouldBeFalse();
    }

    /// <summary>
    /// A value the spec does not define is left out rather than written through.
    /// </summary>
    /// <remarks>
    /// A browser ignores a launch_handler it cannot parse, so an emitted typo behaves exactly like
    /// the feature working: no error, no effect, nothing to notice. Dropping it keeps the manifest
    /// valid, and the site owner sees the same nothing either way, but the manifest stays correct
    /// for every other tool that reads it.
    /// </remarks>
    [Theory]
    [InlineData("navigate_existing")]  // underscore rather than hyphen
    [InlineData("focus existing")]
    [InlineData("nonsense")]
    [InlineData("   ")]
    public void An_unrecognised_launch_handler_is_left_out(string value)
    {
        var manifest = Generator(o => o.Manifest.LaunchHandler = value).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        doc.RootElement.TryGetProperty("launch_handler", out _).ShouldBeFalse();
    }

    /// <summary>
    /// The positive control for the theory above. Without it, dropping every value would pass.
    /// </summary>
    [Theory]
    [InlineData("auto")]
    [InlineData("focus-existing")]
    [InlineData("navigate-existing")]
    [InlineData("navigate-new")]
    [InlineData("NAVIGATE-EXISTING")]  // case and surrounding space are tolerated
    [InlineData("  navigate-new  ")]
    public void Every_client_mode_the_spec_defines_is_written_through(string value)
    {
        var manifest = Generator(o => o.Manifest.LaunchHandler = value).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        doc.RootElement.GetProperty("launch_handler").GetProperty("client_mode")
            .GetString().ShouldBe(value.Trim().ToLowerInvariant());
    }

    [Fact]
    public void The_manifest_carries_the_configured_launch_handler()
    {
        var manifest = Generator(o => o.Manifest.LaunchHandler = "focus-existing").Manifest();

        using var doc = JsonDocument.Parse(manifest);
        var root = doc.RootElement;

        root.TryGetProperty("launch_handler", out var handler).ShouldBeTrue();
        handler.GetProperty("client_mode").GetString().ShouldBe("focus-existing");
    }

    [Theory]
    [InlineData("any")]
    [InlineData("natural")]
    [InlineData("landscape")]
    [InlineData("landscape-primary")]
    [InlineData("landscape-secondary")]
    [InlineData("portrait")]
    [InlineData("portrait-primary")]
    [InlineData("portrait-secondary")]
    public void Every_orientation_the_spec_defines_is_written_through(string value)
    {
        var manifest = Generator(o => o.Manifest.Orientation = value).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        doc.RootElement.GetProperty("orientation").GetString().ShouldBe(value);
    }

    [Theory]
    [InlineData("sideways")]
    [InlineData("portrait_primary")]
    [InlineData("landscape portrait")]
    [InlineData("   ")]
    public void An_unrecognised_orientation_is_left_out(string value)
    {
        var manifest = Generator(o => o.Manifest.Orientation = value).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        doc.RootElement.TryGetProperty("orientation", out _).ShouldBeFalse();
    }

    [Fact]
    public void An_unset_orientation_leaves_the_manifest_unchanged()
    {
        var unset = Generator(o => o.Manifest.Orientation = null).Manifest();
        var invalid = Generator(o => o.Manifest.Orientation = "sideways").Manifest();

        unset.ShouldBe(invalid);
        unset.ShouldNotContain("orientation");
    }

    [Fact]
    public void The_manifest_omits_the_launch_handler_when_unset()
    {
        var manifest = Generator(o => o.Manifest.LaunchHandler = null).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        var root = doc.RootElement;

        root.TryGetProperty("launch_handler", out _).ShouldBeFalse();
    }

    [Fact]
    public void The_manifest_omits_screenshots_by_default()
    {
        using var doc = JsonDocument.Parse(Generator().Manifest());

        doc.RootElement.TryGetProperty("screenshots", out _).ShouldBeFalse();
    }

    [Fact]
    public void The_manifest_carries_configured_screenshots_with_form_factor_and_label()
    {
        var manifest = Generator(o => o.Manifest.Screenshots =
        [
            new PwaScreenshot
            {
                Src = "/media/narrow.png", Sizes = "1080x1920", FormFactor = "narrow", Label = "Home",
            },
            new PwaScreenshot { Src = "/media/plain.png", Sizes = "100x100" },
        ]).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        var shots = doc.RootElement.GetProperty("screenshots");

        shots.GetArrayLength().ShouldBe(2);
        shots[0].GetProperty("src").GetString().ShouldBe("/media/narrow.png");
        shots[0].GetProperty("sizes").GetString().ShouldBe("1080x1920");
        shots[0].GetProperty("type").GetString().ShouldBe("image/png");
        shots[0].GetProperty("form_factor").GetString().ShouldBe("narrow");
        shots[0].GetProperty("label").GetString().ShouldBe("Home");
        shots[1].TryGetProperty("form_factor", out _).ShouldBeFalse();
        shots[1].TryGetProperty("label", out _).ShouldBeFalse();
    }

    [Fact]
    public void An_unrecognised_screenshot_form_factor_is_left_out()
    {
        var manifest = Generator(o => o.Manifest.Screenshots =
            [new PwaScreenshot { Src = "/a.png", Sizes = "1x1", FormFactor = "tablet" }]).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        doc.RootElement.GetProperty("screenshots")[0].TryGetProperty("form_factor", out _).ShouldBeFalse();
    }

    [Fact]
    public void The_manifest_omits_shortcuts_by_default()
    {
        using var doc = JsonDocument.Parse(Generator().Manifest());

        doc.RootElement.TryGetProperty("shortcuts", out _).ShouldBeFalse();
    }

    [Fact]
    public void The_manifest_carries_configured_shortcuts_with_optional_keys_only_when_set()
    {
        var manifest = Generator(o => o.Manifest.Shortcuts =
        [
            new PwaShortcut
            {
                Name = "Blog", ShortName = "News", Description = "Latest posts", Url = "/blog",
                Icons = [new PwaIcon { Src = "/media/blog.png", Sizes = "96x96" }],
            },
            new PwaShortcut { Name = "Contact", Url = "/contact" },
        ]).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        var list = doc.RootElement.GetProperty("shortcuts");

        list.GetArrayLength().ShouldBe(2);
        list[0].GetProperty("name").GetString().ShouldBe("Blog");
        list[0].GetProperty("short_name").GetString().ShouldBe("News");
        list[0].GetProperty("description").GetString().ShouldBe("Latest posts");
        list[0].GetProperty("url").GetString().ShouldBe("/blog");
        list[0].GetProperty("icons")[0].GetProperty("src").GetString().ShouldBe("/media/blog.png");
        list[0].GetProperty("icons")[0].GetProperty("sizes").GetString().ShouldBe("96x96");
        list[0].GetProperty("icons")[0].GetProperty("type").GetString().ShouldBe("image/png");
        list[1].GetProperty("url").GetString().ShouldBe("/contact");
        list[1].TryGetProperty("short_name", out _).ShouldBeFalse();
        list[1].TryGetProperty("description", out _).ShouldBeFalse();
        list[1].TryGetProperty("icons", out _).ShouldBeFalse();
    }

    [Fact]
    public void Shortcuts_without_a_name_or_url_are_left_out()
    {
        var manifest = Generator(o => o.Manifest.Shortcuts =
        [
            new PwaShortcut { Url = "/no-name" },
            new PwaShortcut { Name = "No url" },
            new PwaShortcut { Name = "  ", Url = "/blank" },
            new PwaShortcut { Name = "Kept", Url = "/kept" },
        ]).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        var list = doc.RootElement.GetProperty("shortcuts");

        list.GetArrayLength().ShouldBe(1);
        list[0].GetProperty("name").GetString().ShouldBe("Kept");
    }

    [Fact]
    public void Shortcuts_with_a_non_http_scheme_are_left_out()
    {
        var manifest = Generator(o => o.Manifest.Shortcuts =
        [
            new PwaShortcut { Name = "Js", Url = "javascript:alert(1)" },
            new PwaShortcut { Name = "Data", Url = "data:text/html,x" },
            new PwaShortcut { Name = "Kept", Url = "/kept" },
        ]).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        var list = doc.RootElement.GetProperty("shortcuts");

        list.GetArrayLength().ShouldBe(1);
        list[0].GetProperty("name").GetString().ShouldBe("Kept");
    }

    [Fact]
    public void Shortcut_icons_with_a_blank_src_are_left_out_and_all_blank_means_no_icons()
    {
        var manifest = Generator(o => o.Manifest.Shortcuts =
        [
            new PwaShortcut
            {
                Name = "Mixed",
                Url = "/mixed",
                Icons = [new PwaIcon { Src = " ", Sizes = "96x96" }, new PwaIcon { Src = "/i.png", Sizes = "96x96" }],
            },
            new PwaShortcut { Name = "Blank", Url = "/blank", Icons = [new PwaIcon { Src = "", Sizes = "96x96" }] },
        ]).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        var list = doc.RootElement.GetProperty("shortcuts");

        list[0].GetProperty("icons").GetArrayLength().ShouldBe(1);
        list[1].TryGetProperty("icons", out _).ShouldBeFalse();
    }

    [Fact]
    public void The_manifest_omits_shortcuts_when_none_are_valid()
    {
        var manifest = Generator(o => o.Manifest.Shortcuts = [new PwaShortcut { Name = "No url" }]).Manifest();

        using var doc = JsonDocument.Parse(manifest);
        doc.RootElement.TryGetProperty("shortcuts", out _).ShouldBeFalse();
    }

    private static JsonElement ShareTargetOf(string manifest, out JsonDocument doc)
    {
        doc = JsonDocument.Parse(manifest);
        return doc.RootElement.GetProperty("share_target");
    }

    private static bool HasShareTarget(string manifest)
    {
        using var doc = JsonDocument.Parse(manifest);
        return doc.RootElement.TryGetProperty("share_target", out _);
    }

    [Fact]
    public void The_manifest_is_unchanged_when_no_share_target_is_set()
    {
        const string expected = """
            {
              "name": "App",
              "short_name": "App",
              "start_url": "/",
              "display": "standalone",
              "theme_color": "#ffffff",
              "background_color": "#ffffff",
              "icons": []
            }
            """;

        Generator().Manifest().Replace("\r\n", "\n").ShouldBe(expected.Replace("\r\n", "\n"));
    }

    [Fact]
    public void The_share_target_is_unset_by_default()
    {
        new PwaOptions().Manifest.ShareTarget.ShouldBeNull();
        new PwaShareTarget().Method.ShouldBe("GET");
    }

    [Fact]
    public void A_get_share_target_carries_the_action_method_and_only_the_set_params()
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Params = new PwaShareTargetParams { Title = "title", Url = "link", Text = " " },
        }).Manifest();

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            target.GetProperty("action").GetString().ShouldBe("/share");
            target.GetProperty("method").GetString().ShouldBe("GET");
            target.TryGetProperty("enctype", out _).ShouldBeFalse();
            var p = target.GetProperty("params");
            p.GetProperty("title").GetString().ShouldBe("title");
            p.GetProperty("url").GetString().ShouldBe("link");
            p.TryGetProperty("text", out _).ShouldBeFalse();
            p.TryGetProperty("files", out _).ShouldBeFalse();
        }
    }

    [Fact]
    public void A_post_share_target_with_files_is_multipart()
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Method = "post",
            Params = new PwaShareTargetParams { Title = "title" },
            Files =
            [
                new PwaShareTargetFile { Name = "media", Accept = ["image/*", ".pdf", " "] },
                new PwaShareTargetFile { Name = "", Accept = ["image/*"] },
                new PwaShareTargetFile { Name = "empty", Accept = [] },
            ],
        }).Manifest();

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            target.GetProperty("method").GetString().ShouldBe("POST");
            target.GetProperty("enctype").GetString().ShouldBe("multipart/form-data");
            var files = target.GetProperty("params").GetProperty("files");
            files.GetArrayLength().ShouldBe(1);
            files[0].GetProperty("name").GetString().ShouldBe("media");
            files[0].GetProperty("accept").EnumerateArray().Select(a => a.GetString())
                .ShouldBe(["image/*", ".pdf"]);
        }
    }

    [Fact]
    public void A_post_share_target_without_files_is_urlencoded()
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Method = "POST",
            Params = new PwaShareTargetParams { Text = "text" },
        }).Manifest();

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            target.GetProperty("enctype").GetString().ShouldBe("application/x-www-form-urlencoded");
        }
    }

    [Fact]
    public void Files_are_left_out_of_a_get_share_target()
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Params = new PwaShareTargetParams { Title = "title" },
            Files = [new PwaShareTargetFile { Name = "media", Accept = ["image/*"] }],
        }).Manifest();

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            target.GetProperty("method").GetString().ShouldBe("GET");
            target.GetProperty("params").TryGetProperty("files", out _).ShouldBeFalse();
            target.TryGetProperty("enctype", out _).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("share")]
    [InlineData("//other.example/share")]
    [InlineData("https://other.example/share")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/\\other.example")]
    [InlineData("/sha re")]
    [InlineData("/share#x")]
    public void A_share_target_with_an_invalid_action_is_left_out(string? action)
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = action,
            Params = new PwaShareTargetParams { Title = "title" },
        }).Manifest();

        HasShareTarget(manifest).ShouldBeFalse();
    }

    [Fact]
    public void A_share_target_with_an_unknown_method_is_left_out()
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Method = "PUT",
            Params = new PwaShareTargetParams { Title = "title" },
        }).Manifest();

        HasShareTarget(manifest).ShouldBeFalse();
    }

    [Theory]
    [InlineData("/share", "/share")]
    [InlineData(" /share ", "/share")]
    [InlineData("/share?source=pwa", "/share?source=pwa")]
    [InlineData("/app/share", "/app/share")]
    public void The_share_target_action_is_trimmed_and_written_as_configured(string action, string expected)
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = action,
            Params = new PwaShareTargetParams { Url = "link" },
        }).Manifest();

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            target.GetProperty("action").GetString().ShouldBe(expected);
        }
    }

    [Fact]
    public void A_method_with_spaces_and_lower_case_is_accepted()
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Method = " post ",
            Params = new PwaShareTargetParams { Title = "title" },
        }).Manifest();

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            target.GetProperty("method").GetString().ShouldBe("POST");
        }
    }

    [Fact]
    public void Null_params_and_null_files_do_not_throw()
    {
        var generator = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Method = "POST",
            Params = null!,
            Files = null!,
        });

        var manifest = Should.NotThrow(() => generator.Manifest());

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            target.GetProperty("params").TryGetProperty("files", out _).ShouldBeFalse();
        }
    }

    [Fact]
    public void A_nameless_file_next_to_a_valid_one_keeps_only_the_valid_one()
    {
        var manifest = Generator(o => o.Manifest.ShareTarget = new PwaShareTarget
        {
            Action = "/share",
            Method = "POST",
            Files =
            [
                new PwaShareTargetFile { Name = null, Accept = ["image/*"] },
                new PwaShareTargetFile { Name = "media", Accept = ["image/*"] },
            ],
        }).Manifest();

        var target = ShareTargetOf(manifest, out var doc);
        using (doc)
        {
            var files = target.GetProperty("params").GetProperty("files");
            files.GetArrayLength().ShouldBe(1);
            files[0].GetProperty("name").GetString().ShouldBe("media");
        }
    }

    [Fact]
    public async Task The_client_posts_to_the_route_the_package_actually_serves()
    {
        // This pairing is the one that breaks silently on a rename: the client keeps posting and
        // the endpoint keeps 404ing, and install tracking just quietly stops.
        var client = await _site.Client.GetStringAsync("/baryodev-pwa.js");

        client.ShouldContain("/umbraco/pwa/api/report");

        using var probe = await _site.ReportAsync(
            new { deviceId = $"route-{Guid.NewGuid():N}", displayMode = "standalone", platform = "ios", installed = true });

        probe.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task The_client_registers_the_worker_at_the_path_the_package_serves()
    {
        var client = await _site.Client.GetStringAsync("/baryodev-pwa.js");

        // Written against BASE rather than a literal path. The test host runs at a domain root, so
        // BASE is empty here and a literal "/sw.js" would pass either way; asserting the
        // expression is what makes this fail if the path base is ever dropped again.
        client.ShouldContain("register(BASE + \"/sw.js\"");
        client.ShouldContain("var BASE =");
    }

    [Theory]
    [InlineData("", "\"\"")]
    [InlineData("/umbraco-pwa", "\"/umbraco-pwa\"")]
    [InlineData("/deep/prefix/", "\"/deep/prefix\"")]
    public void The_client_carries_the_path_base_it_was_built_for(string pathBase, string expected)
    {
        // The report endpoint and the service worker are both written from BASE, so a site mounted
        // under a prefix has to receive its prefix here. It used to receive nothing: both URLs were
        // absolute from the domain root, so install reports went somewhere that does not exist and
        // the worker registration failed outright, taking offline support with it.
        //
        // The trailing slash case matters on its own: "/deep/prefix/" + "/sw.js" would produce a
        // double slash, which a browser reads as a protocol-relative URL to a host called "sw.js".
        var script = Generator().Client(pathBase);

        script.ShouldContain($"var BASE = {expected};");

        // Declared is not the same as used, and asserting only the declaration is how the first
        // version of this test passed against the very bug it describes: BASE was emitted
        // correctly while both URLs still ignored it. These pin the two places that have to read
        // it, and no absolute form of either may survive anywhere in the script.
        script.ShouldContain("fetch(BASE + \"/umbraco/pwa/api/report\"");
        script.ShouldContain("register(BASE + \"/sw.js\"");
        script.ShouldNotContain("fetch(\"/umbraco/pwa/api/report\"");
        script.ShouldNotContain("register(\"/sw.js\"");
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("minimal-ui")]
    public void A_site_that_does_not_ask_for_fullscreen_does_not_count_fullscreen_as_installed(string display)
    {
        // (display-mode: fullscreen) matches a browser someone pressed F11 in, not only an
        // installed app, so it is an install signal only when this site's manifest asked for it.
        // Without this every visitor who went fullscreen was recorded as an install, and the
        // dashboard's adoption number was inflated by a keystroke.
        var script = Generator(o => o.Manifest.Display = display).Client();

        script.ShouldContain($"var MANIFEST_DISPLAY = \"{display}\";");
        script.ShouldContain("if (mode === \"fullscreen\") return MANIFEST_DISPLAY === \"fullscreen\";");
    }

    [Fact]
    public void Every_cache_write_in_the_service_worker_is_guarded()
    {
        // The navigation branch used to write unconditionally while its two neighbours checked
        // the response first, so a 404 or a maintenance page served during a deploy became that
        // URL's offline experience until the cache version changed.
        //
        // Asserted structurally rather than by looking for the one line that was wrong, so a
        // fourth branch added later is covered without anyone remembering to come back here.
        var worker = Generator().ServiceWorker();
        var lines = worker.Split('\n');

        // Runtime writes go through putBounded (the cache cap), so each call site is a write, and
        // the precache still calls c.put directly. The helper's own c.put is the one raw write
        // inside putBounded, asserted below so no other raw write can hide.
        var writes = lines
            .Select((line, index) => (line, index))
            .Where(x => (x.line.Contains("putBounded(") && !x.line.Contains("function putBounded"))
                || x.line.Contains("c.put(NAV_FALLBACK"))
            .ToList();

        // Pinned, so the test cannot pass by finding nothing to check. Three fetch branches
        // and the precache. Counting only the branches is how the precache slipped past this
        // test on the change that introduced it.
        writes.Count.ShouldBe(4);

        // Every other raw write is the helper's own, and the helper is only ever handed a
        // response by the guarded call sites counted above.
        // The third and fourth raw writes are the activation record and the offline-use counters,
        // responses the worker builds itself rather than ones from the network, so there is nothing
        // to guard.
        lines.Count(l => l.Contains("c.put(")).ShouldBe(4);
        lines.Count(l => l.Contains("c.put(req, resp)")).ShouldBe(1);
        lines.Count(l => l.Contains("c.put(META_KEY, new Response(")).ShouldBe(1);
        lines.Count(l => l.Contains("c.put(USE_KEY, new Response(")).ShouldBe(1);

        // addAll stores whatever it receives, so it cannot be guarded. The call form, not the
        // word, because the generator explains in a comment why it does not use it.
        worker.ShouldNotContain(".addAll(");

        var unguarded = writes
            .Where(x =>
            {
                var from = writes.LastOrDefault(w => w.index < x.index) is { line: not null } prev
                    ? prev.index + 1
                    : 0;

                var span = string.Join(
                    "\n",
                    lines.Skip(from).Take(x.index - from + 1));

                // The call form inside an if, so the helper definitions between call sites
                // (function cacheable(resp), function storable(resp)) cannot satisfy it.
                return !span.Contains("if (storable(resp))")
                    && !span.Contains("if (!storable(resp))")
                    && !span.Contains("if (!cacheable(resp))");
            })
            .Select(x => x.index + 1)
            .ToList();

        unguarded.ShouldBeEmpty();

        // The guard lives in one function now. An inline copy is how the branches drifted apart.
        worker.ShouldNotContain("resp.ok && resp.type");
    }

    [Fact]
    public void The_service_worker_precaches_the_navigation_fallback()
    {
        // Without this the fallback is only cached if the visitor happened to navigate to it
        // while online, so the offline page was missing for exactly the person who needed it.
        var worker = Generator(o => o.ServiceWorker.NavigationFallback = "/offline").ServiceWorker();
        var install = InstallHandler(worker);

        worker.ShouldContain("const NAV_FALLBACK = \"/offline\"");
        install.ShouldContain("waitUntil");
        install.ShouldContain("fetch(NAV_FALLBACK, { cache: \"reload\"");
        install.ShouldContain("AbortSignal.timeout(FALLBACK_FETCH_MS)");
        install.ShouldContain("c.put(NAV_FALLBACK, repaired)");
        install.ShouldContain("cacheable(resp)");
    }

    [Fact]
    public void The_fallback_asset_fetches_bypass_the_http_cache()
    {
        var worker = Generator(o => o.ServiceWorker.NavigationFallback = "/offline").ServiceWorker();

        worker.ShouldContain("fetch(href, { cache: \"reload\"");
    }

    private static string WorkerUpdated(DateTime? updated, string? secret = "secret-one", bool settled = true) =>
        Generator(o =>
        {
            o.ServiceWorker.NavigationFallback = "/offline";
            o.ServiceWorker.PrecacheFallbackAssets = updated is not null;
            o.ServiceWorker.NavigationFallbackUpdated = updated;
            o.ServiceWorker.NavigationFallbackSecret = secret;
            o.ServiceWorker.NavigationFallbackSettled = settled;
        }).ServiceWorker();

    private static string RevisionOf(string worker) =>
        worker.Split('\n').Single(l => l.StartsWith("const NAV_FALLBACK_REV"));

    [Fact]
    public void The_revision_differs_between_two_secrets_and_is_equal_for_the_same_secret_and_date()
    {
        var date = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        RevisionOf(WorkerUpdated(date, "secret-one")).ShouldBe(RevisionOf(WorkerUpdated(date, "secret-one")));
        RevisionOf(WorkerUpdated(date, "secret-one")).ShouldNotBe(RevisionOf(WorkerUpdated(date, "secret-two")));
    }

    [Fact]
    public void The_revision_is_not_the_plain_hash_of_the_date_and_the_secret_is_not_in_the_worker()
    {
        var date = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var worker = WorkerUpdated(date, "secret-one");
        var ticks = date.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

        foreach (var plain in new[] { ticks, "fallback-rev:" + ticks })
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plain)))
                .ToLowerInvariant()[..10];
            worker.ShouldNotContain(hash);
        }

        worker.ShouldNotContain("secret-one");
    }

    [Fact]
    public void The_first_build_after_a_change_and_the_settled_build_give_different_revisions()
    {
        var date = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        var first = RevisionOf(WorkerUpdated(date, settled: false));
        var settled = RevisionOf(WorkerUpdated(date, settled: true));

        first.ShouldNotBe(settled);
        settled.ShouldBe(RevisionOf(WorkerUpdated(date)));
    }

    [Fact]
    public void The_same_ticks_give_the_same_revision_whatever_kind_the_date_has()
    {
        var utc = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var unspecified = new DateTime(utc.Ticks, DateTimeKind.Unspecified);
        var local = new DateTime(utc.Ticks, DateTimeKind.Local);

        RevisionOf(WorkerUpdated(unspecified)).ShouldBe(RevisionOf(WorkerUpdated(utc)));
        RevisionOf(WorkerUpdated(local)).ShouldBe(RevisionOf(WorkerUpdated(utc)));
    }

    [Fact]
    public void A_content_page_worker_deletes_a_refused_copy_and_the_previous_urls_copy()
    {
        var install = InstallHandler(WorkerUpdated(new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc)));
        var worker = WorkerUpdated(new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc));

        install.ShouldContain("settleFallback(true)");
        install.ShouldContain("settleFallback(false)");
        worker.ShouldContain("shell.delete(previous, { ignoreVary: true })");
        worker.ShouldContain("if (refused) await shell.delete(current, { ignoreVary: true })");
        WorkerUpdated(null).ShouldNotContain("settleFallback");
    }

    [Fact]
    public void Every_worker_removes_a_recorded_content_page_that_is_no_longer_the_fallback()
    {
        foreach (var worker in new[] { WorkerUpdated(null), WorkerUpdated(new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc)) })
        {
            worker.ShouldContain("event.waitUntil(dropOldFallback());");
            worker.ShouldContain("c.delete(previous, { ignoreVary: true })");
        }

        WorkerUpdated(null).ShouldContain("meta.delete(FALLBACK_URL_KEY)");
    }

    [Fact]
    public void A_content_page_puts_a_revision_in_the_worker_and_a_static_fallback_does_not()
    {
        var chosen = WorkerUpdated(new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc));
        var configured = WorkerUpdated(null);

        chosen.ShouldContain("const NAV_FALLBACK_REV = \"");
        chosen.ShouldContain("!samePath(new URL(resp.url).pathname, new URL(NAV_FALLBACK, self.location.origin).pathname)");
        configured.ShouldNotContain("NAV_FALLBACK_REV");
        configured.ShouldNotContain("resp.url");
    }

    [Fact]
    public void A_new_update_date_gives_a_new_worker_and_the_same_date_gives_the_same_worker()
    {
        var first = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        WorkerUpdated(first).ShouldBe(WorkerUpdated(first));
        WorkerUpdated(first).ShouldNotBe(WorkerUpdated(first.AddSeconds(1)));
    }

    [Fact]
    public void The_revision_does_not_reveal_the_update_date()
    {
        var worker = WorkerUpdated(new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc));

        worker.ShouldNotContain("2031");
        worker.ShouldNotContain(new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc).Ticks.ToString());
    }

    [Fact]
    public void A_worker_with_no_content_page_has_no_revision_line_at_all()
    {
        var plain = Generator(o => o.ServiceWorker.NavigationFallback = "/offline").ServiceWorker();

        WorkerUpdated(null).ShouldBe(plain);
    }

    [Fact]
    public void A_worker_on_the_default_fallback_has_none_of_the_asset_precache_code()
    {
        var worker = Generator().ServiceWorker();

        worker.ShouldNotContain("precacheFallbackAssets");
        worker.ShouldNotContain("fallbackAssetUrls");
        worker.ShouldNotContain("FALLBACK_ASSET_LIMIT");
        worker.ShouldContain("return caches.open(SHELL).then((c) => c.put(NAV_FALLBACK, repaired));");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_configured_or_chosen_fallback_precaches_the_page_assets_through_the_guarded_writes(bool chosen)
    {
        var worker = Generator(o =>
        {
            if (chosen) o.ServiceWorker.PrecacheFallbackAssets = true;
            else o.ServiceWorker.NavigationFallback = "/offline";
        }).ServiceWorker();
        var lines = worker.Split('\n');

        worker.ShouldContain("await precacheFallbackAssets(copy);");
        worker.IndexOf("c.put(NAV_FALLBACK, repaired)", StringComparison.Ordinal)
            .ShouldBeLessThan(worker.IndexOf("await precacheFallbackAssets(copy);", StringComparison.Ordinal));
        worker.ShouldContain("[^>]{0,2000}");
        worker.ShouldContain("AbortSignal.timeout");
        worker.ShouldContain("const FALLBACK_ASSET_LIMIT = 30;");
        worker.ShouldContain("if (url.origin !== self.location.origin) continue;");
        worker.ShouldContain("SKIP.concat([BACKOFFICE, API_PREFIX])");
        worker.ShouldContain("(storable(resp) ? putBounded(SHELL, new Request(href), resp) : undefined)");
        worker.ShouldNotContain(".addAll(");
        lines.Count(l => l.Contains("c.put(")).ShouldBe(4);
    }

    [Fact]
    public void The_backoffice_is_never_precached_even_when_skip_paths_no_longer_list_it()
    {
        var worker = Generator(o =>
        {
            o.ServiceWorker.NavigationFallback = "/offline";
            o.ServiceWorker.SkipPaths = ["/members/"];
        }).ServiceWorker();

        worker.ShouldContain("const BACKOFFICE = \"/umbraco/\".toLowerCase();");
        worker.ShouldContain("const SKIP = [\"/members/\"];");
    }

    [Fact]
    public void A_fallback_that_will_not_fetch_still_leaves_a_working_service_worker()
    {
        // addAll rejects on a non-2xx, which is right for the cache and wrong for the install:
        // an unreachable fallback must not cost the site its service worker entirely.
        var install = InstallHandler(Generator().ServiceWorker());

        install.ShouldContain(".catch(");
        install.ShouldContain("skipWaiting");
    }

    [Fact]
    public void The_service_worker_honours_what_the_server_said_about_storing_a_response()
    {
        // Cache Storage enforces no HTTP semantics of its own, so a response the server marked
        // no-store or private is stored anyway unless the worker checks.
        var worker = Generator().ServiceWorker();

        worker.ShouldContain("Cache-Control");
        worker.ShouldContain("no-store");
        worker.ShouldContain("private");

        // A redirected response cached under the original URL hands back the target's body for
        // the source address, and a navigation refuses it outright.
        worker.ShouldContain("resp.redirected");
    }

    /// <summary>The install handler, isolated so a match elsewhere in the worker cannot pass.</summary>
    private static string InstallHandler(string worker)
    {
        var start = worker.IndexOf("addEventListener(\"install\"", StringComparison.Ordinal);
        var end = worker.IndexOf("function storable", StringComparison.Ordinal);

        start.ShouldBeGreaterThan(-1);
        end.ShouldBeGreaterThan(start);

        return worker[start..end];
    }

    [Fact]
    public async Task Every_asset_is_reachable_without_signing_in()
    {
        // A visitor is not a backoffice user. If these ever land behind auth the site stops being
        // installable for everyone except editors.
        foreach (var path in new[] { "/manifest.webmanifest", "/sw.js", "/baryodev-pwa.js" })
        {
            var response = await _site.Client.GetAsync(path);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{path} must be anonymous");
        }
    }
}

/// <summary>
/// The install prompt. Without it most visitors never learn the site is installable, because
/// Chrome hides its own prompt behind a menu and iOS has none at all.
/// </summary>
[Collection(UmbracoCollection.Name)]
public class InstallPromptTests
{
    private readonly UmbracoSiteFixture _site;

    public InstallPromptTests(UmbracoSiteFixture site) => _site = site;

    private Task<string> Client() => _site.Client.GetStringAsync("/baryodev-pwa.js");

    private sealed class FixedOptions(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;
        public PwaOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }

    private static PwaAssetGenerator Generator(Action<PwaOptions>? configure = null)
    {
        var options = new PwaOptions();
        configure?.Invoke(options);
        return new PwaAssetGenerator(new FixedOptions(options));
    }

    [Fact]
    public async Task The_prompt_waits_for_the_browser_to_confirm_the_site_qualifies()
    {
        // An Install button that cannot install anything is worse than no button, so on Android
        // the banner is only built inside the beforeinstallprompt handler.
        var source = await Client();

        source.ShouldContain("beforeinstallprompt");
        source.ShouldContain("e.preventDefault()");
    }

    [Fact]
    public async Task IOS_gets_instructions_because_it_has_no_install_api()
    {
        var source = await Client();

        source.ShouldContain("Add to Home Screen");

        // iPadOS reports itself as a Mac, so touch points are the only way to tell them apart.
        source.ShouldContain("MacIntel");
        source.ShouldContain("maxTouchPoints");
    }

    [Fact]
    public async Task The_prompt_is_suppressed_in_the_backoffice()
    {
        // An editor does not need to be asked to install the site they are editing.
        var source = await Client();

        source.ShouldContain("HIDE_ON");
        source.ShouldContain("\"/umbraco\"");
    }

    [Fact]
    public async Task Dismissal_is_remembered()
    {
        var source = await Client();

        source.ShouldContain("bd_pwa_dismissed");
        source.ShouldContain("localStorage.setItem(DISMISS_KEY");
    }

    [Fact]
    public async Task The_prompt_waits_for_the_default_engagement_thresholds()
    {
        var source = await Client();

        source.ShouldContain("var MIN_VISITS = 2;");
        source.ShouldContain("var MIN_SCROLL = 50;");
        source.ShouldContain("var MIN_SECONDS = 30;");
        source.ShouldContain("whenEngaged(");
        source.ShouldContain("bd_pwa_visits");
    }

    [Fact]
    public async Task Either_page_threshold_at_zero_makes_the_visitor_engaged_at_once()
    {
        var source = await Client();

        source.ShouldContain("if (MIN_SCROLL <= 0 || MIN_SECONDS <= 0) { ready(); return; }");
        source.ShouldNotContain("MIN_SCROLL <= 0 && MIN_SECONDS <= 0");
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(50, 0)]
    [InlineData(0, 0)]
    public void A_zero_page_threshold_is_emitted_as_zero(int scroll, int seconds)
    {
        var options = new PwaOptions();
        options.InstallPrompt.MinScrollPercent = scroll;
        options.InstallPrompt.MinSecondsOnPage = seconds;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain($"var MIN_SCROLL = {scroll};");
        source.ShouldContain($"var MIN_SECONDS = {seconds};");
    }

    [Fact]
    public async Task The_prompt_is_built_only_after_the_engagement_check()
    {
        var source = await Client();

        // The banner call sites sit inside whenEngaged or show(), never straight in maybePrompt.
        var engaged = source.IndexOf("whenEngaged(function", StringComparison.Ordinal);
        engaged.ShouldBeGreaterThan(-1);
        source.IndexOf("function show()", StringComparison.Ordinal).ShouldBeGreaterThan(-1);
    }

    [Fact]
    public void Engagement_thresholds_come_from_the_options()
    {
        var options = new PwaOptions();
        options.InstallPrompt.MinVisits = 3;
        options.InstallPrompt.MinScrollPercent = 80;
        options.InstallPrompt.MinSecondsOnPage = 10;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var MIN_VISITS = 3;");
        source.ShouldContain("var MIN_SCROLL = 80;");
        source.ShouldContain("var MIN_SECONDS = 10;");
    }

    [Fact]
    public async Task The_update_notice_is_off_by_default()
    {
        var source = await Client();

        source.ShouldContain("var UPDATE_NOTICE = false;");
    }

    [Fact]
    public void Enabling_the_update_notice_with_default_texts_puts_it_on()
    {
        var options = new PwaOptions();
        options.UpdateNotice.Enabled = true;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var UPDATE_NOTICE = true;");
        source.ShouldContain("var UPDATE_TEXT = \"A new version is available.\";");
        source.ShouldContain("var UPDATE_BUTTON = \"Reload\";");
        source.ShouldContain("var UPDATE_DISMISS = \"Dismiss\";");
    }

    [Fact]
    public void The_update_notice_options_reach_the_script_and_text_is_encoded()
    {
        var options = new PwaOptions();
        options.UpdateNotice.Enabled = false;
        options.UpdateNotice.Message = "Neue Version \"bereit\"";
        options.UpdateNotice.ButtonText = "Neu laden";

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var UPDATE_NOTICE = false;");
        source.ShouldContain("var UPDATE_TEXT = \"Neue Version \\u0022bereit\\u0022\";");
        source.ShouldContain("var UPDATE_BUTTON = \"Neu laden\";");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_update_notice_button_text_falls_back_to_the_default(string blank)
    {
        var options = new PwaOptions();
        options.UpdateNotice.ButtonText = blank;
        options.UpdateNotice.DismissText = blank;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var UPDATE_BUTTON = \"Reload\";");
        source.ShouldContain("var UPDATE_DISMISS = \"Dismiss\";");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_update_notice_message_falls_back_to_the_default(string blank)
    {
        var options = new PwaOptions();
        options.UpdateNotice.Message = blank;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var UPDATE_TEXT = \"A new version is available.\";");
    }

    [Fact]
    public async Task The_offline_notice_is_off_by_default()
    {
        var source = await Client();

        source.ShouldContain("var OFFLINE_NOTICE = false;");
    }

    [Fact]
    public void Enabling_the_offline_notice_with_default_texts_puts_it_on()
    {
        var options = new PwaOptions();
        options.OfflineNotice.Enabled = true;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var OFFLINE_NOTICE = true;");
        source.ShouldContain("var OFFLINE_TEXT = \"You are offline. Some pages may not load until the connection is back.\";");
        source.ShouldContain("var OFFLINE_DISMISS = \"Dismiss\";");
    }

    [Fact]
    public void The_offline_notice_options_reach_the_script_and_text_is_encoded()
    {
        var options = new PwaOptions();
        options.OfflineNotice.Message = "Kein \"Netz\"";
        options.OfflineNotice.DismissText = "Schliessen";

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var OFFLINE_TEXT = \"Kein \\u0022Netz\\u0022\";");
        source.ShouldContain("var OFFLINE_DISMISS = \"Schliessen\";");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_offline_notice_texts_fall_back_to_the_defaults(string blank)
    {
        var options = new PwaOptions();
        options.OfflineNotice.Message = blank;
        options.OfflineNotice.DismissText = blank;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var OFFLINE_TEXT = \"You are offline. Some pages may not load until the connection is back.\";");
        source.ShouldContain("var OFFLINE_DISMISS = \"Dismiss\";");
    }

    [Theory]
    [InlineData("#ffffff", "#000")]
    [InlineData("#fff", "#000")]
    [InlineData("#1e3a8a", "#fff")]
    [InlineData("#000", "#fff")]
    [InlineData("rebeccapurple", "#fff")]
    [InlineData("#12", "#fff")]
    public void The_banner_button_text_contrasts_with_the_accent(string accent, string expected)
    {
        var options = new PwaOptions();
        options.InstallPrompt.AccentColor = accent;

        var source = new PwaAssetGenerator(new FixedOptions(options)).Client();

        source.ShouldContain("var ACCENT_TEXT = \"" + expected + "\";");
        source.ShouldContain("\"color:\" + ACCENT_TEXT");
        source.ShouldNotContain("\"color:#fff\"");
    }

    [Fact]
    public void Suppression_compares_site_relative_paths_under_a_path_base()
    {
        var source = new PwaAssetGenerator(new FixedOptions(new PwaOptions())).Client("/app");

        source.ShouldContain("var BASE = \"/app\";");
        source.ShouldContain("var base = normalisePath(BASE);");
        source.ShouldContain("path.slice(base.length)");
    }

    [Fact]
    public async Task The_prompt_never_shows_to_someone_who_already_installed()
    {
        var source = await Client();

        source.ShouldContain("if (displayMode() !== \"browser\") return;");
    }

    [Fact]
    public async Task Configured_text_is_escaped_before_it_reaches_innerHTML()
    {
        // These values come from appsettings rather than a visitor, so this is defence in depth
        // rather than a live hole. It costs nothing and removes the question entirely.
        var source = await Client();

        source.ShouldContain("escapeHtml(APP_NAME)");
        source.ShouldContain("escapeHtml(PROMPT_TEXT)");
    }

    [Fact]
    public async Task The_banner_is_announced_to_assistive_technology()
    {
        var source = await Client();

        source.ShouldContain("setAttribute(\"role\", \"dialog\")");
        source.ShouldContain("aria-label");
    }

    [Fact]
    public async Task No_generated_script_compares_a_raw_pathname()
    {
        // The category, not the two call sites that had the bug. URL.pathname is case-sensitive
        // and still percent-encoded; ASP.NET routing is neither, so /Umbraco/ and /%75mbraco/
        // serve the backoffice while a raw comparison against "/umbraco/" misses both.
        //
        // Enumerating the known call sites is exactly how the gap survived a green suite the
        // first time, so the rule is that pathname may only be read as an argument to
        // normalisePath, and every comparison works on what that returns.
        // The routes are read off the controller rather than listed here. A hand-written list is
        // the same mistake one level up: it would cover the two scripts that exist today and say
        // nothing about a third, which is exactly how the gap this rule exists for got in.
        var routes = typeof(PwaAssetsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpGetAttribute>())
            .Select(a => a.Template)
            .Where(t => t is not null && t.EndsWith(".js", StringComparison.Ordinal))
            .Select(t => t!)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        // If this ever finds nothing, the reflection has drifted from the controller and every
        // assertion below would vacuously pass.
        routes.Count.ShouldBeGreaterThanOrEqualTo(2, "no generated scripts found on the controller");

        foreach (var route in routes)
        {
            var source = await _site.Client.GetStringAsync(route);

            var reads = source
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => !l.StartsWith("//"))
                .Where(l => l.Contains("pathname"))
                .ToList();

            // The three reads the rule permits: the helper's signature, the one line inside it
            // that touches the parameter, and a call site feeding it. Anything else is a raw read.
            bool Permitted(string l) =>
                l == "function normalisePath(pathname) {"
                || l is "let p = pathname;" or "var p = pathname;"
                || (l.Contains("normalisePath(") && l.EndsWith(".pathname);"));

            // Forbids the category rather than counting lines. A fourth read fails here whatever
            // it looks like, and a refactor that changes nothing about how pathname is handled
            // no longer has to come and update a number.
            reads.Where(l => !Permitted(l))
                .ShouldBeEmpty($"{route} reads pathname outside normalisePath");

            // And the positive half, so the test cannot pass by the script having no pathname
            // handling at all.
            reads.Count(l => l == "function normalisePath(pathname) {")
                .ShouldBe(1, $"{route} should define normalisePath exactly once");
            reads.Count(l => l.Contains("normalisePath(") && l.EndsWith(".pathname);"))
                .ShouldBe(1, $"{route} should feed normalisePath exactly once");
        }
    }

    [Fact]
    public void A_worker_with_content_sync_off_is_the_same_as_one_with_the_option_absent_and_has_no_handler()
    {
        var absent = Generator().ServiceWorker();
        var off = Generator(o => o.ServiceWorker.ContentSync.Enabled = false).ServiceWorker();

        off.ShouldBe(absent);
        off.ShouldNotContain("periodicsync");
        off.ShouldNotContain("baryodev-pwa-content");
        off.ShouldNotContain("isSkipped");
    }

    [Fact]
    public void A_worker_with_content_sync_on_handles_the_tag_and_fetches_without_credentials()
    {
        var worker = Generator(o => o.ServiceWorker.ContentSync.Enabled = true).ServiceWorker();

        worker.ShouldContain("self.addEventListener(\"periodicsync\"");
        worker.ShouldContain("const SYNC_TAG = \"baryodev-pwa-content\";");
        worker.ShouldContain("if (e.tag === SYNC_TAG) e.waitUntil(sync());");
        worker.ShouldContain("credentials: \"omit\"");
        worker.ShouldContain("cache: \"no-store\"");
        worker.ShouldNotContain(".addAll(");
    }

    [Fact]
    public void A_worker_with_content_sync_on_keeps_the_skip_rule_in_one_place()
    {
        var worker = Generator(o => o.ServiceWorker.ContentSync.Enabled = true).ServiceWorker();

        worker.Split("SKIP.some(").Length.ShouldBe(2);
        worker.ShouldContain("if (isSkipped(path)) return;");
    }

    [Fact]
    public void A_worker_with_content_sync_on_writes_the_changes_url_under_the_path_base_and_the_page_cap()
    {
        var worker = Generator(o =>
        {
            o.ServiceWorker.ContentSync.Enabled = true;
            o.ServiceWorker.ContentSync.MaxPages = 7;
        }).ServiceWorker("/app");

        worker.ShouldContain("const SYNC_URL = \"/app/umbraco/pwa/api/changes\";");
        worker.ShouldContain("const SYNC_MAX_PAGES = 7;");
    }

    [Fact]
    public void A_client_with_content_sync_on_registers_the_tag_with_the_interval_in_milliseconds()
    {
        var generator = Generator(o =>
        {
            o.ServiceWorker.ContentSync.Enabled = true;
            o.ServiceWorker.ContentSync.MinIntervalHours = 6;
        });

        var client = generator.Client();

        client.ShouldContain("var SYNC_TAG = \"baryodev-pwa-content\";");
        client.ShouldContain("var SYNC_INTERVAL = 21600000;");
        client.ShouldContain("reg.periodicSync.register(SYNC_TAG, { minInterval: SYNC_INTERVAL })");
        client.ShouldContain("\"periodic-background-sync\"");
        client.ShouldContain("isInstalledMode(displayMode())");
        generator.ServiceWorker().ShouldContain("const SYNC_TAG = \"baryodev-pwa-content\";");
    }

    [Theory]
    [InlineData(0, "3600000")]
    [InlineData(-5, "3600000")]
    [InlineData(48, "172800000")]
    public void A_client_clamps_the_sync_interval_to_at_least_one_hour(int hours, string expected)
    {
        var client = Generator(o =>
        {
            o.ServiceWorker.ContentSync.Enabled = true;
            o.ServiceWorker.ContentSync.MinIntervalHours = hours;
        }).Client();

        client.ShouldContain("var SYNC_INTERVAL = " + expected + ";");
    }

    [Fact]
    public void A_client_with_content_sync_off_only_cleans_up_and_never_registers_or_asks_permission()
    {
        var client = Generator(o => o.ServiceWorker.ContentSync.Enabled = false).Client();

        client.ShouldContain("reg.periodicSync.getTags()");
        client.ShouldContain("reg.periodicSync.unregister(SYNC_TAG)");
        client.ShouldNotContain("periodicSync.register(");
        client.ShouldNotContain("periodic-background-sync");
        client.ShouldNotContain("SYNC_INTERVAL");
    }
}
