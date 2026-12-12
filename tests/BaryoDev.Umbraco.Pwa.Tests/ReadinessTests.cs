using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core.Services;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The installability preflight.
/// </summary>
/// <remarks>
/// This feature exists because of a failure found while deploying this package's own demo: the
/// manifest pointed at icons that returned 404, so Chrome silently declined to offer installation.
/// Nothing errored and nothing logged. These tests pin the checks that would have caught it.
/// </remarks>
[Collection(UmbracoCollection.Name)]
public class ReadinessTests
{
    private readonly UmbracoSiteFixture _site;

    public ReadinessTests(UmbracoSiteFixture site) => _site = site;

    private async Task<PwaReadiness> Check()
    {
        var service = _site.Resolve<IPwaReadinessService>();
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        return await service.CheckAsync(context.Request);
    }

    /// <summary>Runs the check with one icon swapped in, leaving the rest of the config alone.</summary>
    private async Task<PwaReadiness> CheckWith(PwaIcon icon)
    {
        var options = _site.Resolve<IOptionsMonitor<PwaOptions>>().CurrentValue;
        var original = options.Manifest.Icons.ToList();

        try
        {
            options.Manifest.Icons.RemoveAll(i => i.Sizes == icon.Sizes && i.Purpose is null);
            options.Manifest.Icons.Add(icon);
            return await Check();
        }
        finally
        {
            options.Manifest.Icons.Clear();
            options.Manifest.Icons.AddRange(original);
        }
    }

    private async Task<PwaCheck> MemberCheck(
        bool hasProtectedContent,
        bool markPrivate = true,
        params string[] skipPaths)
    {
        var options = new PwaOptions
        {
            MarkSignedInResponsesPrivate = markPrivate,
            Manifest = new PwaManifestOptions { Name = "Member check", StartUrl = "/demo.html" },
        };

        if (skipPaths.Length > 0)
        {
            options.ServiceWorker.SkipPaths = [.. skipPaths];
        }

        var service = new PwaReadinessService(
            new StaticOptionsMonitor(options),
            new StubHttpClientFactory(new StubHttpMessageHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound))),
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            hasProtectedContent ? new StubPublicAccess("/members") : new StubPublicAccess());

        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");

        var readiness = await service.CheckAsync(context.Request);
        return readiness.Checks.Single(c => c.Name == "Member content stays out of the cache");
    }

    private async Task<PwaCheck> ImportCheck(params string[] imports)
    {
        var options = new PwaOptions
        {
            Manifest = new PwaManifestOptions { Name = "Import check", StartUrl = "/demo.html" },
        };
        options.ServiceWorker.ImportScripts = [.. imports];

        var service = new PwaReadinessService(
            new StaticOptionsMonitor(options),
            new StubHttpClientFactory(new StubHttpMessageHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound))),
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            new StubPublicAccess());

        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");

        var readiness = await service.CheckAsync(context.Request);
        return readiness.Checks.Single(c => c.Name == "Imported worker scripts are valid");
    }

    private async Task<PwaCheck> ForwardedCheck(string scheme, string host, string? forwardedProto)
    {
        var options = new PwaOptions
        {
            Manifest = new PwaManifestOptions { Name = "Forwarded check", StartUrl = "/demo.html" },
        };

        var service = new PwaReadinessService(
            new StaticOptionsMonitor(options),
            new StubHttpClientFactory(new StubHttpMessageHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound))),
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            new StubPublicAccess());

        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        if (forwardedProto is not null) context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;

        var readiness = await service.CheckAsync(context.Request);
        return readiness.Checks.Single(c => c.Name == "Forwarded headers");
    }

    [Fact]
    public async Task Plain_https_is_not_warned_about_forwarded_headers()
    {
        var check = await ForwardedCheck("https", "example.test", null);

        check.Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task Https_with_the_forwarded_header_still_present_is_not_warned()
    {
        // Forwarded headers applied but a second proxy hop left the header behind.
        var check = await ForwardedCheck("https", "example.test", "https");

        check.Passed.ShouldBeTrue();
    }

    [Theory]
    [InlineData("https")]
    [InlineData("HTTPS")]
    [InlineData("https, http")]
    public async Task Http_with_a_forwarded_https_header_is_warned_and_names_the_fix(string header)
    {
        var check = await ForwardedCheck("http", "example.test", header);

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue("the backoffice is what breaks, so this cannot block");
        check.Detail.ShouldContain("UseForwardedHeaders");
        check.Detail.ShouldContain("ID2083");
        check.Detail.ShouldContain("KnownProxies");
    }

    [Fact]
    public async Task Localhost_over_http_with_no_forwarded_header_is_not_warned()
    {
        var check = await ForwardedCheck("http", "localhost:5000", null);

        check.Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task Http_with_a_forwarded_http_header_is_not_warned()
    {
        // A proxy in front that is not terminating TLS. Plain HTTP, which the HTTPS check covers.
        var check = await ForwardedCheck("http", "example.test", "http");

        check.Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task Dropped_import_scripts_are_named_in_an_advisory_check()
    {
        var check = await ImportCheck("/ok.js", "https://evil.example/x.js");

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("https://evil.example/x.js");
        check.Detail.ShouldNotContain("/ok.js");
    }

    [Fact]
    public async Task Valid_or_absent_import_scripts_pass_the_check()
    {
        (await ImportCheck()).Passed.ShouldBeTrue();
        (await ImportCheck("/ok.js")).Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_site_that_turned_the_protection_off_and_excluded_nothing_is_warned()
    {
        var check = await MemberCheck(hasProtectedContent: true, markPrivate: false);

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue("a warning, not something that blocks installation");
        check.Detail.ShouldContain("SkipPaths");
    }

    [Fact]
    public async Task A_site_with_the_protection_on_is_not_warned()
    {
        // The default. A check that nags a correctly configured site is a check people learn to
        // ignore, which costs more than it saves.
        (await MemberCheck(hasProtectedContent: true, markPrivate: true)).Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_site_that_excluded_its_member_paths_by_hand_is_not_warned()
    {
        (await MemberCheck(hasProtectedContent: true, markPrivate: false, "/umbraco/", "/members/"))
            .Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_site_with_no_protected_content_is_never_warned()
    {
        (await MemberCheck(hasProtectedContent: false, markPrivate: false)).Passed.ShouldBeTrue();
    }

    private async Task<PwaReadiness> CheckRemoteWith(
        HttpMessageHandler handler,
        CancellationToken ct = default)
    {
        var options = new PwaOptions
        {
            Manifest = new PwaManifestOptions
            {
                Name = "Remote icon test",
                StartUrl = "/demo.html",
                Icons =
                [
                    new PwaIcon { Src = "https://cdn.example.test/icon.png", Sizes = "192x192" },
                    new PwaIcon { Src = "/icon-512.png", Sizes = "512x512" },
                ],
            },
        };

        var service = new PwaReadinessService(
            new StaticOptionsMonitor(options),
            new StubHttpClientFactory(handler),
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            new StubPublicAccess());

        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");

        return await service.CheckAsync(context.Request, ct);
    }

    private sealed class StaticOptionsMonitor(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;

        public PwaOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<CancellationToken, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory(cancellationToken));
    }

    [Fact]
    public async Task A_remote_icon_served_as_an_image_passes()
    {
        // The positive control for the four below. Each of them asserts a failure or a throw, so
        // a remote branch that refused everything would pass all four.
        var readiness = await CheckRemoteWith(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47])
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") },
                },
            }));

        var check = readiness.Checks.Single(c => c.Name == "Icon 192x192");
        check.Passed.ShouldBeTrue();
        check.Detail.ShouldBe("https://cdn.example.test/icon.png");
    }

    [Fact]
    public async Task A_remote_icon_with_a_non_success_status_reports_the_http_status()
    {
        var readiness = await CheckRemoteWith(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)));

        var check = readiness.Checks.Single(c => c.Name == "Icon 192x192");
        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("HTTP 503");
    }

    [Fact]
    public async Task A_remote_icon_served_with_a_non_image_content_type_is_rejected()
    {
        var readiness = await CheckRemoteWith(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("not an image")
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain") },
                },
            }));

        var check = readiness.Checks.Single(c => c.Name == "Icon 192x192");
        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("served as text/plain, not an image");
    }

    [Fact]
    public async Task A_remote_icon_request_exception_becomes_a_failed_check_without_leaking_the_exception()
    {
        // This used to interpolate ex.Message straight into the detail, which is rendered in the
        // backoffice and written to the application log. HttpClient messages name hosts, ports and
        // TLS particulars, so a probe of an internal address answered with a description of it.
        var readiness = await CheckRemoteWith(new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("connection refused to 10.0.0.5:6379")));

        var check = readiness.Checks.Single(c => c.Name == "Icon 192x192");
        check.Passed.ShouldBeFalse();

        // The site owner is told what to do about it.
        check.Detail.ShouldContain("could not be reached");

        // And nothing about what the server saw. Asserted piece by piece: a single check on the
        // whole message would still pass if only the host survived.
        check.Detail.ShouldNotContain("InvalidOperationException");
        check.Detail.ShouldNotContain("connection refused");
        check.Detail.ShouldNotContain("10.0.0.5");
        check.Detail.ShouldNotContain("6379");
    }

    [Fact]
    public async Task Cancellation_of_a_remote_icon_request_propagates()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var serviceTask = CheckRemoteWith(
            new StubHttpMessageHandler(ct => throw new OperationCanceledException(ct)),
            cancellation.Token);

        await Should.ThrowAsync<OperationCanceledException>(() => serviceTask);
    }


    /// <summary>Runs the check with StartUrl swapped in, leaving the rest of the config alone.</summary>
    private async Task<PwaReadiness> CheckWithStartUrl(string startUrl)
    {
        var options = _site.Resolve<IOptionsMonitor<PwaOptions>>().CurrentValue;
        var original = options.Manifest.StartUrl;

        try
        {
            options.Manifest.StartUrl = startUrl;
            return await Check();
        }
        finally
        {
            options.Manifest.StartUrl = original;
        }
    }

    [Fact]
    public async Task An_icon_that_does_not_exist_is_reported_rather_than_ignored()
    {
        // The scenario this whole feature exists for: an icon is configured, so nothing looks
        // wrong, but the file is not there and the browser silently declines to install.
        //
        // Written against a deliberately missing path rather than against "no icons configured".
        // An earlier version relied on the fixture having none, and it passed for the wrong
        // reason: the icons WERE inherited from appsettings, and the check was failing on a bug
        // where a leading slash parsed as a file:// URI. Fixing the bug turned the test red,
        // which is the only reason it was noticed.
        var readiness = await CheckWith(new PwaIcon { Src = "/definitely-not-here.png", Sizes = "192x192" });

        readiness.Installable.ShouldBeFalse();

        var check = readiness.Checks.Single(c => c.Name == "Icon 192x192");
        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("definitely-not-here.png");
    }

    [Fact]
    public async Task An_icon_src_with_a_query_string_and_fragment_is_found_on_disk()
    {
        var readiness = await CheckWith(new PwaIcon
        {
            Src = "/icon-192.png?width=192&height=192&rmode=pad&format=png&v=ab12cd34#x",
            Sizes = "192x192",
        });

        var check = readiness.Checks.Single(c => c.Name == "Icon 192x192");
        check.Passed.ShouldBeTrue();
        check.Detail.ShouldContain("width=192");
    }

    [Fact]
    public async Task A_missing_icon_with_a_query_string_is_still_reported_missing()
    {
        var readiness = await CheckWith(new PwaIcon { Src = "/definitely-not-here.png?width=192", Sizes = "192x192" });

        readiness.Checks.Single(c => c.Name == "Icon 192x192").Passed.ShouldBeFalse();
    }

    [Fact]
    public async Task An_icon_path_with_an_encoded_dot_dot_segment_is_not_found_and_does_not_throw()
    {
        var readiness = await CheckWith(new PwaIcon { Src = "/%2e%2e/%2e%2e/appsettings.json", Sizes = "192x192" });

        readiness.Checks.Single(c => c.Name == "Icon 192x192").Passed.ShouldBeFalse();
    }

    [Fact]
    public async Task A_generated_icon_is_reachable_without_a_file_on_disk_and_a_configured_one_is_not()
    {
        var generated = await CheckWith(new PwaIcon
        {
            Src = "/media/not-on-disk/logo.png?width=192&height=192&format=png",
            Sizes = "192x192",
            FromMedia = true,
        });
        var configured = await CheckWith(new PwaIcon
        {
            Src = "/media/not-on-disk/logo.png?width=192&height=192&format=png",
            Sizes = "192x192",
        });

        var check = generated.Checks.Single(c => c.Name == "Icon 192x192");
        check.Passed.ShouldBeTrue();
        check.Detail.ShouldContain("chosen media image");
        configured.Checks.Single(c => c.Name == "Icon 192x192").Passed.ShouldBeFalse();
    }

    [Fact]
    public async Task One_icon_declaring_both_required_sizes_satisfies_both_checks()
    {
        // sizes is a space separated set, and declaring one file for several sizes is both legal
        // and common for an SVG. Matching the attribute whole told those sites their 192 icon was
        // "not configured" and that Chrome would refuse to install them, while Chrome, which parses
        // sizes as a token list, was installing them.
        var options = _site.Resolve<IOptionsMonitor<PwaOptions>>().CurrentValue;
        var original = options.Manifest.Icons.ToList();

        try
        {
            options.Manifest.Icons.Clear();
            options.Manifest.Icons.Add(new PwaIcon
            {
                Src = original.First().Src,
                Sizes = "192x192 512x512",
            });

            var readiness = await Check();

            readiness.Checks.Single(c => c.Name == "Icon 192x192").Passed.ShouldBeTrue();
            readiness.Checks.Single(c => c.Name == "Icon 512x512").Passed.ShouldBeTrue();
        }
        finally
        {
            options.Manifest.Icons.Clear();
            options.Manifest.Icons.AddRange(original);
        }
    }

    [Fact]
    public async Task A_configured_icon_that_exists_passes()
    {
        // The other half. Without this, the check could report everything as broken and still
        // look like it was working.
        var readiness = await Check();

        readiness.Checks.Single(c => c.Name == "Icon 192x192").Passed
            .ShouldBeTrue("the demo site ships this icon under wwwroot");
    }

    [Fact]
    public async Task A_site_relative_path_is_not_mistaken_for_a_file_uri()
    {
        // On Linux and macOS, Uri.TryCreate("/icon.png", UriKind.Absolute, ...) succeeds as a
        // file:// URI. Treating that as remote sends every ordinary icon down the HTTP branch,
        // where it dies with "the 'file' scheme is not supported". Platform-specific, and only on
        // the platforms this actually ships to.
        var readiness = await Check();

        foreach (var check in readiness.Checks.Where(c => c.Name.StartsWith("Icon")))
        {
            check.Detail.ShouldNotContain("file", Case.Insensitive,
                "a site-relative icon must never be resolved as a file:// URI");
        }
    }

    [Fact]
    public async Task Every_failing_check_explains_what_to_do()
    {
        // A check that says "failed" and nothing else just moves the mystery.
        var readiness = await Check();

        foreach (var check in readiness.Checks.Where(c => !c.Passed))
        {
            check.Detail.ShouldNotBeNullOrWhiteSpace($"{check.Name} must explain itself");
            check.Detail.Length.ShouldBeGreaterThan(20, $"{check.Name} needs a usable explanation");
        }
    }

    [Fact]
    public async Task A_configured_name_passes()
    {
        var readiness = await Check();

        readiness.Checks.ShouldContain(c => c.Name == "Manifest has a name" && c.Passed);
    }

    [Fact]
    public async Task Https_is_checked_because_a_service_worker_will_not_register_without_it()
    {
        var readiness = await Check();

        readiness.Checks.ShouldContain(c => c.Name == "Served over HTTPS" && c.Passed);
    }

    [Fact]
    public async Task Localhost_counts_as_secure()
    {
        // Otherwise every local development setup would report itself as broken.
        var service = _site.Resolve<IPwaReadinessService>();
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 5000);

        var readiness = await service.CheckAsync(context.Request);

        readiness.Checks.Single(c => c.Name == "Served over HTTPS").Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task Advisory_checks_do_not_block_installability()
    {
        // A missing maskable icon is a cosmetic problem on Android, not a reason to report the
        // site as broken.
        var readiness = await Check();

        var maskable = readiness.Checks.Single(c => c.Name == "Maskable icon");
        maskable.Advisory.ShouldBeTrue();
    }


    private async Task<PwaCheck> ScreenshotCheck(params PwaScreenshot[] shots)
    {
        var options = _site.Resolve<IOptionsMonitor<PwaOptions>>().CurrentValue;
        var original = options.Manifest.Screenshots.ToList();

        try
        {
            options.Manifest.Screenshots = [.. shots];
            return (await Check()).Checks.Single(c => c.Name == "Install screenshots");
        }
        finally
        {
            options.Manifest.Screenshots = original;
        }
    }

    [Fact]
    public async Task No_screenshots_is_an_advisory_naming_mobile_and_desktop()
    {
        var check = await ScreenshotCheck();

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("mobile");
        check.Detail.ShouldContain("desktop");
    }

    [Fact]
    public async Task Only_a_narrow_screenshot_is_an_advisory_naming_desktop()
    {
        var check = await ScreenshotCheck(
            new PwaScreenshot { Src = "/n.png", Sizes = "1080x1920", FormFactor = "narrow" });

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("desktop");
        check.Detail.ShouldNotContain("mobile shows");
    }

    [Fact]
    public async Task Only_a_wide_screenshot_is_an_advisory_naming_mobile()
    {
        var check = await ScreenshotCheck(
            new PwaScreenshot { Src = "/w.png", Sizes = "1920x1080", FormFactor = "wide" });

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("mobile");
        check.Detail.ShouldNotContain("desktop shows");
    }

    [Fact]
    public async Task Narrow_and_wide_screenshots_pass_the_advisory()
    {
        var check = await ScreenshotCheck(
            new PwaScreenshot { Src = "/n.png", Sizes = "1080x1920", FormFactor = "narrow" },
            new PwaScreenshot { Src = "/w.png", Sizes = "1920x1080", FormFactor = "wide" });

        check.Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task The_screenshots_advisory_never_blocks()
    {
        var check = await ScreenshotCheck();

        check.Advisory.ShouldBeTrue();
        (await Check()).Checks.Where(c => c.Name == "Install screenshots")
            .ShouldAllBe(c => c.Advisory);
    }

    private async Task<PwaCheck> ShortcutCheck(params PwaShortcut[] shortcuts) =>
        await ShortcutCheckInScope(null, shortcuts);

    private async Task<PwaCheck> ShortcutCheckInScope(string? scope, params PwaShortcut[] shortcuts)
    {
        var options = _site.Resolve<IOptionsMonitor<PwaOptions>>().CurrentValue;
        var original = options.Manifest.Shortcuts.ToList();
        var originalScope = options.Manifest.Scope;

        try
        {
            options.Manifest.Scope = scope;
            options.Manifest.Shortcuts = [.. shortcuts];
            return (await Check()).Checks.Single(c => c.Name == "App shortcuts");
        }
        finally
        {
            options.Manifest.Shortcuts = original;
            options.Manifest.Scope = originalScope;
        }
    }

    private async Task<PwaCheck> ShareTargetCheck(PwaShareTarget? target, string? scope = null)
    {
        var options = _site.Resolve<IOptionsMonitor<PwaOptions>>().CurrentValue;
        var original = options.Manifest.ShareTarget;
        var originalScope = options.Manifest.Scope;

        try
        {
            options.Manifest.Scope = scope;
            options.Manifest.ShareTarget = target;
            return (await Check()).Checks.Single(c => c.Name == "Share target");
        }
        finally
        {
            options.Manifest.ShareTarget = original;
            options.Manifest.Scope = originalScope;
        }
    }

    private async Task<PwaReadiness> CheckWithContentSync(bool enabled, bool serveAssets = true)
    {
        var options = _site.Resolve<IOptionsMonitor<PwaOptions>>().CurrentValue;
        var originalEnabled = options.ServiceWorker.ContentSync.Enabled;
        var originalServe = options.ServeAssets;

        try
        {
            options.ServiceWorker.ContentSync.Enabled = enabled;
            options.ServeAssets = serveAssets;
            return await Check();
        }
        finally
        {
            options.ServiceWorker.ContentSync.Enabled = originalEnabled;
            options.ServeAssets = originalServe;
        }
    }

    [Fact]
    public async Task The_content_sync_check_is_absent_while_the_option_is_off()
    {
        var readiness = await CheckWithContentSync(false);

        readiness.Checks.ShouldNotContain(c => c.Name == "Content sync");
        readiness.Checks.ShouldContain(c => c.Name == "Share target");
    }

    [Fact]
    public async Task The_content_sync_check_says_what_it_needs_and_does_not_block()
    {
        var check = (await CheckWithContentSync(true)).Checks.Single(c => c.Name == "Content sync");

        check.Passed.ShouldBeTrue();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("installed app");
        check.Detail.ShouldContain("Chromium");
        check.Detail.ShouldContain("Other browsers ignore it");
    }

    [Fact]
    public async Task The_content_sync_check_warns_when_the_scripts_are_not_served()
    {
        var check = (await CheckWithContentSync(true, serveAssets: false)).Checks.Single(c => c.Name == "Content sync");

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("ServeAssets is off");
    }

    private sealed class CountingHandler : IPwaFormSubmissionHandler
    {
        public static int Built;
        public static int Called;

        public CountingHandler() => Interlocked.Increment(ref Built);

        public Task<PwaFormSubmissionResult> SubmitAsync(PwaFormSubmission submission, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Called);
            return Task.FromResult(PwaFormSubmissionResult.Accepted());
        }
    }

    private sealed class ThrowingHandler : IPwaFormSubmissionHandler
    {
        public ThrowingHandler() => throw new InvalidOperationException("secret connection string");

        public Task<PwaFormSubmissionResult> SubmitAsync(PwaFormSubmission submission, CancellationToken cancellationToken) =>
            Task.FromResult(PwaFormSubmissionResult.Accepted());
    }

    private async Task<PwaReadiness> CheckForms(
        bool enabled,
        bool withHandler,
        params string[] formIds) =>
        await CheckForms(enabled, withHandler, useScopes: true, formIds);

    private async Task<PwaReadiness> CheckForms(
        bool enabled,
        bool withHandler,
        bool useScopes,
        string[] formIds,
        bool throwingHandler = false)
    {
        var options = new PwaOptions
        {
            Manifest = new PwaManifestOptions { Name = "Forms check", StartUrl = "/demo.html" },
        };
        options.FormSync.Enabled = enabled;
        options.FormSync.FormIds = [.. formIds];

        var services = new ServiceCollection();
        if (throwingHandler) services.AddScoped<IPwaFormSubmissionHandler, ThrowingHandler>();
        else if (withHandler) services.AddScoped<IPwaFormSubmissionHandler, CountingHandler>();
        using var provider = services.BuildServiceProvider();

        var service = new PwaReadinessService(
            new StaticOptionsMonitor(options),
            new StubHttpClientFactory(new StubHttpMessageHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound))),
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            new StubPublicAccess(),
            useScopes ? provider.GetRequiredService<IServiceScopeFactory>() : null);

        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        return await service.CheckAsync(context.Request);
    }

    [Fact]
    public async Task The_forms_sync_check_is_absent_while_the_option_is_off()
    {
        var readiness = await CheckForms(false, withHandler: true, "contact");

        readiness.Checks.ShouldNotContain(c => c.Name == "Forms sync");
    }

    [Fact]
    public async Task The_forms_sync_check_warns_when_no_handler_is_registered()
    {
        var check = (await CheckForms(true, withHandler: false, "contact")).Checks.Single(c => c.Name == "Forms sync");

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("IPwaFormSubmissionHandler");
    }

    [Fact]
    public async Task The_forms_sync_check_warns_when_no_form_ids_are_listed()
    {
        var check = (await CheckForms(true, withHandler: true)).Checks.Single(c => c.Name == "Forms sync");

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("FormIds");
    }

    [Fact]
    public async Task The_forms_sync_check_passes_with_a_handler_and_names_how_many_forms_are_listed()
    {
        var built = CountingHandler.Built;
        var called = CountingHandler.Called;

        var readiness = await CheckForms(true, withHandler: true, "contact", "newsletter");
        var check = readiness.Checks.Single(c => c.Name == "Forms sync");

        check.Passed.ShouldBeTrue();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("2 forms");
        readiness.Installable.ShouldBe(readiness.Checks.Where(c => !c.Advisory).All(c => c.Passed));
        CountingHandler.Built.ShouldBe(built);
        CountingHandler.Called.ShouldBe(called);
    }

    [Fact]
    public async Task The_forms_sync_check_does_not_throw_when_the_handler_constructor_throws()
    {
        var readiness = await CheckForms(true, withHandler: true, useScopes: true, ["contact"], throwingHandler: true);
        var check = readiness.Checks.Single(c => c.Name == "Forms sync");

        check.Passed.ShouldBeTrue("registration is all it checks, and the handler is never built");
        check.Detail.ShouldNotContain("secret connection string");
    }

    [Fact]
    public async Task The_forms_sync_check_warns_when_there_is_no_scope_factory()
    {
        var check = (await CheckForms(true, withHandler: true, useScopes: false, ["contact"]))
            .Checks.Single(c => c.Name == "Forms sync");

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("No IPwaFormSubmissionHandler is registered");
    }

    [Fact]
    public async Task The_forms_sync_check_does_not_count_blank_or_duplicate_form_ids()
    {
        var check = (await CheckForms(true, withHandler: true, "contact", "contact", "", "  "))
            .Checks.Single(c => c.Name == "Forms sync");

        check.Passed.ShouldBeTrue();
        check.Detail.ShouldContain("1 form is");
    }

    [Fact]
    public async Task The_forms_sync_check_does_not_count_form_ids_the_endpoints_refuse()
    {
        var check = (await CheckForms(true, withHandler: true, new string('x', 201)))
            .Checks.Single(c => c.Name == "Forms sync");

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("FormIds");
    }

    private static PwaShareTarget ValidShare() => new()
    {
        Action = "/share",
        Params = new PwaShareTargetParams { Url = "link" },
    };

    [Fact]
    public async Task A_valid_share_target_passes_and_notes_that_ios_does_not_support_it()
    {
        var check = await ShareTargetCheck(ValidShare());

        check.Passed.ShouldBeTrue();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("iOS does not support share targets");
    }

    [Fact]
    public async Task No_share_target_passes_without_blocking()
    {
        var check = await ShareTargetCheck(null);

        check.Passed.ShouldBeTrue();
        check.Advisory.ShouldBeTrue();
    }

    [Fact]
    public async Task A_share_target_with_an_invalid_action_is_named()
    {
        var share = ValidShare();
        share.Action = "https://other.example/share";

        var check = await ShareTargetCheck(share);

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("Action must be a path on this site");
    }

    [Fact]
    public async Task A_share_target_action_outside_the_scope_is_named()
    {
        var check = await ShareTargetCheck(ValidShare(), "/app/");

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("outside Manifest.Scope '/app/'");
    }

    [Fact]
    public async Task A_share_target_action_inside_the_scope_passes()
    {
        var share = ValidShare();
        share.Action = "/app/share";

        (await ShareTargetCheck(share, "/app/")).Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task Files_with_the_get_method_are_named()
    {
        var share = ValidShare();
        share.Files = [new PwaShareTargetFile { Name = "media", Accept = ["image/*"] }];

        var check = await ShareTargetCheck(share);

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("Files are declared with Method GET");
    }

    [Fact]
    public async Task Files_with_the_post_method_pass()
    {
        var share = ValidShare();
        share.Method = "POST";
        share.Files = [new PwaShareTargetFile { Name = "media", Accept = ["image/*"] }];

        (await ShareTargetCheck(share)).Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_post_share_target_whose_only_file_has_no_name_shares_nothing()
    {
        var share = new PwaShareTarget
        {
            Action = "/share",
            Method = "POST",
            Files = [new PwaShareTargetFile { Name = null, Accept = ["image/*"] }],
        };

        var check = await ShareTargetCheck(share);

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("nothing would be shared");
        check.Detail.ShouldContain("a file entry needs a Name and at least one Accept value");
    }

    [Fact]
    public async Task A_file_with_a_name_and_no_accept_is_named()
    {
        var share = ValidShare();
        share.Method = "POST";
        share.Files = [new PwaShareTargetFile { Name = "media", Accept = [] }];

        var check = await ShareTargetCheck(share);

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("a file entry needs a Name and at least one Accept value");
    }

    [Theory]
    [InlineData("/share#x", false)]
    [InlineData("/share?source=pwa", true)]
    public async Task A_share_target_action_with_a_fragment_is_named_and_a_query_is_kept(string action, bool passes)
    {
        var share = ValidShare();
        share.Action = action;

        var check = await ShareTargetCheck(share);

        check.Passed.ShouldBe(passes);
        if (!passes)
            check.Detail.ShouldContain("Action must be a path on this site");
    }

    [Fact]
    public async Task A_share_target_with_no_params_and_no_files_is_named()
    {
        var check = await ShareTargetCheck(new PwaShareTarget { Action = "/share" });

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("nothing would be shared");
    }

    [Fact]
    public async Task An_svg_icon_with_sizes_any_counts_as_large_enough()
    {
        var check = await ShortcutCheck(new PwaShortcut
        {
            Name = "Svg",
            Url = "/svg",
            Icons = [new PwaIcon { Src = "/i.svg", Sizes = "48x48 ANY", Type = "image/svg+xml" }],
        });

        check.Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_javascript_shortcut_url_is_left_out_and_named()
    {
        var check = await ShortcutCheck(
            new PwaShortcut { Name = "Evil", Url = "javascript:alert(1)", Icons = [Icon("96x96")] });

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("'Evil'");
        check.Detail.ShouldContain("not http or https");
    }

    [Fact]
    public async Task An_absolute_shortcut_url_is_named()
    {
        var check = await ShortcutCheck(
            new PwaShortcut { Name = "Away", Url = "https://other.example/x", Icons = [Icon("96x96")] });

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("'Away'");
        check.Detail.ShouldContain("another origin");
    }

    [Fact]
    public async Task A_shortcut_url_outside_the_scope_is_named()
    {
        var check = await ShortcutCheckInScope("/app/",
            new PwaShortcut { Name = "Outside", Url = "/blog", Icons = [Icon("96x96")] });

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("'Outside'");
        check.Detail.ShouldContain("outside Manifest.Scope");
    }

    [Fact]
    public async Task A_relative_shortcut_url_inside_the_scope_passes()
    {
        var check = await ShortcutCheckInScope("/app/",
            new PwaShortcut { Name = "Inside", Url = "/app/page?x=1", Icons = [Icon("96x96")] });

        check.Passed.ShouldBeTrue();
    }

    private static PwaIcon Icon(string sizes) => new() { Src = "/i.png", Sizes = sizes };

    [Fact]
    public async Task No_shortcuts_passes_the_advisory_as_optional()
    {
        var check = await ShortcutCheck();

        check.Passed.ShouldBeTrue();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("Optional");
    }

    [Fact]
    public async Task A_shortcut_without_a_name_or_url_is_named_as_left_out()
    {
        var check = await ShortcutCheck(
            new PwaShortcut { Url = "/no-name", Icons = [Icon("96x96")] },
            new PwaShortcut { Name = "No url", Icons = [Icon("96x96")] });

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
        check.Detail.ShouldContain("'/no-name' (no name)");
        check.Detail.ShouldContain("'No url' (no url)");
    }

    [Fact]
    public async Task A_shortcut_without_a_96px_icon_is_named_as_getting_a_generic_one()
    {
        var check = await ShortcutCheck(
            new PwaShortcut { Name = "Small", Url = "/small", Icons = [Icon("48x48")] },
            new PwaShortcut { Name = "None", Url = "/none" },
            new PwaShortcut { Name = "Fine", Url = "/fine", Icons = [Icon("192x192")] });

        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("'Small'");
        check.Detail.ShouldContain("'None'");
        check.Detail.ShouldNotContain("'Fine'");
        check.Detail.ShouldContain("generic");
    }

    [Fact]
    public async Task A_complete_shortcut_passes_the_advisory()
    {
        var check = await ShortcutCheck(
            new PwaShortcut { Name = "Fine", Url = "/fine", Icons = [Icon("96x96")] });

        check.Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task The_shortcuts_advisory_never_blocks()
    {
        var check = await ShortcutCheck(new PwaShortcut());

        check.Passed.ShouldBeFalse();
        check.Advisory.ShouldBeTrue();
    }

    [Fact]
    public async Task A_start_url_at_an_empty_site_root_is_reported()
    {
        // Found on a real iPhone. Add to Home Screen worked, every check was green, and the
        // installed app opened on Umbraco's "your website doesn't contain any published content
        // yet" placeholder. StartUrl defaults to "/", and nothing is published there.
        //
        // This fails worse than the missing icon that created this feature. A missing icon is
        // loud: Chrome refuses to install and you notice. A bad start URL is silent. It installs,
        // the icon is right, and the failure only appears the first time somebody taps it.
        var readiness = await CheckWithStartUrl("/");

        var check = readiness.Checks.Single(c => c.Name == "Start URL has content");
        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("published", Case.Insensitive);
        readiness.Installable.ShouldBeFalse();
    }

    [Fact]
    public async Task A_start_url_pointing_at_a_real_page_passes()
    {
        // The other half. The test site serves demo.html from wwwroot, which is exactly the fix
        // the deployed demo needed.
        var readiness = await CheckWithStartUrl("/demo.html");

        readiness.Checks.Single(c => c.Name == "Start URL has content").Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_start_url_that_points_nowhere_is_reported()
    {
        var readiness = await CheckWithStartUrl("/no-such-page.html");

        var check = readiness.Checks.Single(c => c.Name == "Start URL has content");
        check.Passed.ShouldBeFalse();
        check.Detail.ShouldContain("no-such-page.html");
    }

    [Fact]
    public async Task The_readiness_endpoint_is_backoffice_only()
    {
        // It reports configuration details, so it is not for anonymous callers.
        var response = await _site.Client.GetAsync(
            "/umbraco/management/api/v1/baryodev/pwa/readiness");

        response.StatusCode.ShouldBeOneOf(
            System.Net.HttpStatusCode.Unauthorized, System.Net.HttpStatusCode.Forbidden);
    }
}
