using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core.Services;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The settings endpoints. The controller is driven directly, as in <see cref="DashboardApiTests"/>,
/// because a backoffice token cannot be had in this host. The anonymous and wrong-section cases
/// are in <see cref="BackofficeAccessTests"/> and the browser tests.
/// </summary>
[Collection(UmbracoCollection.Name)]
public class PwaSettingsApiTests : IDisposable
{
    private readonly UmbracoSiteFixture _site;
    private readonly IPwaSettingsStore _store;

    public PwaSettingsApiTests(UmbracoSiteFixture site)
    {
        _site = site;
        _store = site.Resolve<IPwaSettingsStore>();
        _store.Reset();
    }

    public void Dispose() => _store.Reset();

    private static ControllerContext Context()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("example.test");
        return new ControllerContext { HttpContext = http };
    }

    private PwaSettingsController Controller() =>
        new(_site.Services) { ControllerContext = Context() };

    private static T Body<T>(IActionResult result, int status) where T : class
    {
        var objectResult = result.ShouldBeAssignableTo<ObjectResult>();
        objectResult.StatusCode.ShouldBe(status);
        return objectResult.Value.ShouldBeOfType<T>();
    }

    private PwaSettingsView Get() => Body<PwaSettingsView>(Controller().Get(), 200);

    private async Task<IActionResult> PutAsync(long revision, Action<PwaManifestSettings> set)
    {
        var request = new PwaSettingsSaveRequest { Revision = revision, Manifest = new PwaManifestSettings() };
        set(request.Manifest);
        return await Controller().Put(request, CancellationToken.None);
    }

    private async Task<JsonElement> ManifestAsync()
    {
        var body = await _site.Client.GetStringAsync("/manifest.webmanifest");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [Fact]
    public async Task Settings_show_what_is_configured_saved_and_in_use_apart()
    {
        var fresh = Get();
        fresh.Stored.ShouldBeNull();
        fresh.Config.Name.ShouldBe("Fixture Site");
        fresh.Effective.Name.ShouldBe("Fixture Site");

        Body<PwaSettingsSaveResult>(await PutAsync(fresh.Revision, m => m.Name = "Saved Name"), 200);

        var view = Get();
        view.Stored!.Name.ShouldBe("Saved Name");
        view.Config.Name.ShouldBe("Fixture Site");
        view.Effective.Name.ShouldBe("Saved Name");
    }

    [Fact]
    public async Task A_valid_save_changes_the_manifest_at_once_and_returns_the_next_revision()
    {
        var before = Get().Revision;

        var saved = Body<PwaSettingsSaveResult>(await PutAsync(before, m =>
        {
            m.ThemeColor = "#123456";
            m.Orientation = "portrait";
        }), 200);

        saved.Revision.ShouldBe(before + 1);
        var manifest = await ManifestAsync();
        manifest.GetProperty("theme_color").GetString().ShouldBe("#123456");
        manifest.GetProperty("orientation").GetString().ShouldBe("portrait");
    }

    [Fact]
    public async Task A_blank_field_in_a_save_returns_that_field_to_appsettings()
    {
        var first = Body<PwaSettingsSaveResult>(await PutAsync(Get().Revision, m =>
        {
            m.Name = "Saved Name";
            m.ThemeColor = "#123456";
        }), 200);
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Saved Name");

        Body<PwaSettingsSaveResult>(await PutAsync(first.Revision, m =>
        {
            m.Name = "   ";
            m.ThemeColor = "#123456";
        }), 200);

        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Fixture Site");
        (await ManifestAsync()).GetProperty("theme_color").GetString().ShouldBe("#123456");
        Get().Stored!.Name.ShouldBeNull();
    }

    public static TheoryData<string, string> BadFields => new()
    {
        { "startUrl", "https://evil.example/" },
        { "startUrl", "//evil.example/" },
        { "startUrl", "relative" },
        { "startUrl", "/a b" },
        { "startUrl", "/a\tb" },        { "display", "sideways" },
        { "themeColor", "red" },
        { "backgroundColor", "#12345" },
        { "orientation", "sideways" },
        { "name", TooLong },
        { "description", TooLong },
    };

    private const string TooLong = "too long";

    [Fact]
    public async Task A_name_of_exactly_2000_characters_is_accepted_and_2001_is_refused()
    {
        var name = new string('x', 2000);

        var saved = Body<PwaSettingsSaveResult>(await PutAsync(Get().Revision, m => m.Name = name), 200);
        Get().Stored!.Name.ShouldBe(name);

        var refused = await PutAsync(saved.Revision, m => m.Name = name + "x");
        Body<PwaSettingsErrors>(refused, 400).Errors.ShouldContain(e => e.Field == "name");
        Get().Stored!.Name.ShouldBe(name);
    }

    [Fact]
    public async Task A_value_with_surrounding_spaces_is_stored_trimmed()
    {
        Body<PwaSettingsSaveResult>(await PutAsync(Get().Revision, m => m.Name = "  Padded  "), 200);

        Get().Stored!.Name.ShouldBe("Padded");
    }

    [Fact]
    public async Task A_missing_body_is_a_400_on_revision_and_writes_nothing()
    {
        var before = Get().Revision;

        var result = await Controller().Put(null!, CancellationToken.None);

        Body<PwaSettingsErrors>(result, 400).Errors.ShouldContain(e => e.Field == "revision" && e.Message.Length > 0);
        Get().Revision.ShouldBe(before);
    }

    [Fact]
    public async Task A_missing_revision_is_a_400_on_revision_and_writes_nothing()
    {
        var before = Get().Revision;

        var result = await Controller().Put(new PwaSettingsSaveRequest
        {
            Manifest = new PwaManifestSettings { Name = "Nope" },
        }, CancellationToken.None);

        Body<PwaSettingsErrors>(result, 400).Errors.ShouldContain(e => e.Field == "revision");
        Get().Revision.ShouldBe(before);
        Get().Stored.ShouldBeNull();
    }

    [Fact]
    public async Task A_null_manifest_is_a_400_on_manifest_and_does_not_clear_saved_fields()
    {
        var saved = Body<PwaSettingsSaveResult>(await PutAsync(Get().Revision, m => m.Name = "Kept"), 200);

        var result = await Controller().Put(new PwaSettingsSaveRequest
        {
            Revision = saved.Revision,
            Manifest = null,
        }, CancellationToken.None);

        Body<PwaSettingsErrors>(result, 400).Errors.ShouldContain(e => e.Field == "manifest");
        Get().Stored!.Name.ShouldBe("Kept");
        Get().Revision.ShouldBe(saved.Revision);
    }

    [Fact]
    public async Task An_explicit_manifest_with_every_field_null_is_a_valid_save_that_clears_them()
    {
        var saved = Body<PwaSettingsSaveResult>(await PutAsync(Get().Revision, m => m.Name = "Gone"), 200);

        var cleared = Body<PwaSettingsSaveResult>(await PutAsync(saved.Revision, _ => { }), 200);

        cleared.Revision.ShouldBe(saved.Revision + 1);
        Get().Stored.ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(BadFields))]
    public async Task A_field_rule_failure_is_a_400_naming_the_field_and_writes_nothing(string field, string value)
    {
        if (value == TooLong) value = new string('x', PwaSettingsOverlay.MaxFieldLength + 1);
        var before = Get();

        var result = await PutAsync(before.Revision, m =>
            typeof(PwaManifestSettings).GetProperty(char.ToUpperInvariant(field[0]) + field[1..])!.SetValue(m, value));

        var errors = Body<PwaSettingsErrors>(result, 400);
        errors.Errors.ShouldContain(e => e.Field == field && e.Message.Length > 0);
        var after = Get();
        after.Revision.ShouldBe(before.Revision);
        after.Stored.ShouldBeNull();
    }

    [Fact]
    public async Task A_stale_revision_is_a_409_with_the_current_revision_and_writes_nothing()
    {
        var saved = Body<PwaSettingsSaveResult>(await PutAsync(Get().Revision, m => m.Name = "First"), 200);

        var result = await PutAsync(saved.Revision - 1, m => m.Name = "Second");

        Body<PwaSettingsRevision>(result, 409).Revision.ShouldBe(saved.Revision);
        Get().Stored!.Name.ShouldBe("First");
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("First");
    }

    [Fact]
    public async Task Delete_resets_every_saved_field_and_moves_the_revision()
    {
        var saved = Body<PwaSettingsSaveResult>(await PutAsync(Get().Revision, m =>
        {
            m.Name = "Saved Name";
            m.Orientation = "landscape";
        }), 200);

        var deleted = Body<PwaSettingsRevision>(Controller().Delete(), 200);

        deleted.Revision.ShouldBeGreaterThan(saved.Revision);
        Get().Stored.ShouldBeNull();
        var manifest = await ManifestAsync();
        manifest.GetProperty("name").GetString().ShouldBe("Fixture Site");
        manifest.TryGetProperty("orientation", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Anonymous_callers_get_401_on_every_settings_verb()
    {
        const string path = "/umbraco/management/api/v1/baryodev/pwa/settings";

        (await _site.Client.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await _site.Client.PutAsJsonAsync(path, new PwaSettingsSaveRequest())).StatusCode
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await _site.Client.DeleteAsync(path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void The_settings_controller_carries_the_settings_section_policy()
    {
        var authorize = typeof(PwaSettingsController)
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), inherit: true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>();

        authorize.ShouldContain(
            a => a.Policy == global::Umbraco.Cms.Web.Common.Authorization.AuthorizationPolicies.SectionAccessSettings);
    }

    /// <summary>
    /// A site built from its own configuration, so the readiness outcome before a save is chosen by
    /// the test rather than by the shared fixture.
    /// </summary>
    private readonly StubFactory _factory = new();

    private PwaSettingsController ControllerFor(
        Dictionary<string, string?> settings,
        out PwaOptions options,
        Action<PwaOptions>? inCode = null,
        IPwaSettingsStore? store = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        options = configuration.GetSection(PwaOptions.SectionName).Get<PwaOptions>()!;
        inCode?.Invoke(options);
        var monitor = new StaticOptionsMonitor(options);
        var configured = new PwaConfiguredManifest();
        configured.Set(options.Manifest);

        var readiness = new PwaReadinessService(
            monitor,
            _factory,
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            new StubPublicAccess());

        var services = new ServiceCollection()
            .AddSingleton(store ?? _store)
            .AddSingleton<IOptionsMonitor<PwaOptions>>(monitor)
            .AddSingleton(new PwaSettingsValidator(monitor, configured, readiness))
            .BuildServiceProvider();

        return new PwaSettingsController(services) { ControllerContext = Context() };
    }

    private static Dictionary<string, string?> Installable(string display = "standalone") => new()
    {
        ["BaryoDev:Pwa:Manifest:Name"] = "Installable",
        ["BaryoDev:Pwa:Manifest:Display"] = display,
        ["BaryoDev:Pwa:Manifest:StartUrl"] = "/demo.html",
        ["BaryoDev:Pwa:Manifest:Icons:0:Src"] = "/icon-192.png",
        ["BaryoDev:Pwa:Manifest:Icons:0:Sizes"] = "192x192",
        ["BaryoDev:Pwa:Manifest:Icons:1:Src"] = "/icon-512.png",
        ["BaryoDev:Pwa:Manifest:Icons:1:Sizes"] = "512x512",
    };

    private List<(string Field, PwaCheck Check)> EditableChecksOf(PwaOptions options) =>
        new PwaReadinessService(
            new StaticOptionsMonitor(options),
            _factory,
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            new StubPublicAccess()).EditableChecks(options);

    [Fact]
    public void The_editable_checks_map_each_field_to_the_check_name_the_dashboard_shows()
    {
        var checks = EditableChecksOf(new PwaOptions());

        checks.Select(c => (c.Field, c.Check.Name)).ShouldBe(
        [
            ("name", "Manifest has a name"),
            ("display", "Display mode is app-like"),
            ("startUrl", "Start URL has content"),
        ]);
    }

    [Fact]
    public async Task The_editable_checks_are_the_same_checks_the_full_readiness_list_runs()
    {
        var options = new PwaOptions();
        var service = new PwaReadinessService(
            new StaticOptionsMonitor(options),
            _factory,
            _site.Resolve<IWebHostEnvironment>(),
            _site.Resolve<IDocumentUrlService>(),
            new StubPublicAccess());

        var full = await service.CheckAsync(Context().HttpContext.Request);

        foreach (var (_, check) in service.EditableChecks(options))
        {
            full.Checks.ShouldContain(c => c.Name == check.Name);
        }
    }

    [Fact]
    public async Task A_save_makes_no_outbound_request_even_with_an_absolute_icon_url()
    {
        var settings = Installable();
        settings["BaryoDev:Pwa:Manifest:Icons:0:Src"] = "https://cdn.example/icon-192.png";
        var controller = ControllerFor(settings, out _);

        var result = await controller.Put(new PwaSettingsSaveRequest
        {
            Revision = _store.Read().Revision,
            Manifest = new PwaManifestSettings { ThemeColor = "#123456" },
        }, CancellationToken.None);

        Body<PwaSettingsSaveResult>(result, 200);
        _factory.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_display_that_would_make_an_installable_site_uninstallable_is_a_400_on_display()
    {
        var controller = ControllerFor(Installable(), out var options);
        EditableChecksOf(options).ShouldAllBe(c => c.Check.Passed, "the precondition: all pass before the save");
        var before = _store.Read().Revision;

        var result = await controller.Put(new PwaSettingsSaveRequest
        {
            Revision = before,
            Manifest = new PwaManifestSettings { Display = "browser" },
        }, CancellationToken.None);

        Body<PwaSettingsErrors>(result, 400).Errors.ShouldContain(e => e.Field == "display");
        _store.Read().Revision.ShouldBe(before);
    }

    [Fact]
    public async Task A_check_that_already_fails_is_only_a_warning_so_the_save_goes_through()
    {
        var controller = ControllerFor(Installable("browser"), out var options);
        EditableChecksOf(options).ShouldContain(c => c.Field == "display" && !c.Check.Passed);
        var before = _store.Read().Revision;

        var result = await controller.Put(new PwaSettingsSaveRequest
        {
            Revision = before,
            Manifest = new PwaManifestSettings { Display = "browser", ThemeColor = "#123456" },
        }, CancellationToken.None);

        var saved = Body<PwaSettingsSaveResult>(result, 200);
        saved.Revision.ShouldBe(before + 1);
        saved.Warnings.ShouldContain(w => w.StartsWith("Display mode is app-like"));
    }

    [Fact]
    public async Task A_start_url_that_would_open_on_nothing_is_a_400_on_start_url()
    {
        var controller = ControllerFor(Installable(), out _);

        var result = await controller.Put(new PwaSettingsSaveRequest
        {
            Revision = _store.Read().Revision,
            Manifest = new PwaManifestSettings { StartUrl = "/no-such-page-anywhere" },
        }, CancellationToken.None);

        Body<PwaSettingsErrors>(result, 400).Errors.ShouldContain(e => e.Field == "startUrl");
    }

    [Fact]
    public async Task An_advisory_failure_elsewhere_is_not_reported_by_a_save()
    {
        var settings = Installable();
        settings["BaryoDev:Pwa:Manifest:Shortcuts:0:Url"] = "/demo.html";
        var controller = ControllerFor(settings, out _);

        var result = await controller.Put(new PwaSettingsSaveRequest
        {
            Revision = _store.Read().Revision,
            Manifest = new PwaManifestSettings { ThemeColor = "#123456" },
        }, CancellationToken.None);

        Body<PwaSettingsSaveResult>(result, 200).Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_name_set_only_in_code_does_not_block_a_save_of_another_field_and_shows_as_config()
    {
        var settings = Installable();
        settings.Remove("BaryoDev:Pwa:Manifest:Name");
        var controller = ControllerFor(settings, out _, o => o.Manifest.Name = "From code");

        var result = await controller.Put(new PwaSettingsSaveRequest
        {
            Revision = _store.Read().Revision,
            Manifest = new PwaManifestSettings { ThemeColor = "#123456" },
        }, CancellationToken.None);

        Body<PwaSettingsSaveResult>(result, 200);
        Body<PwaSettingsView>(controller.Get(), 200).Config.Name.ShouldBe("From code");
    }

    [Fact]
    public async Task A_read_that_did_not_happen_is_a_503_on_get_put_and_delete()
    {
        var unreadable = new UnreadableStore();
        var controller = ControllerFor(Installable(), out _, store: unreadable);

        var get = controller.Get();
        var put = await controller.Put(new PwaSettingsSaveRequest
        {
            Revision = 0,
            Manifest = new PwaManifestSettings { ThemeColor = "#123456" },
        }, CancellationToken.None);
        var delete = controller.Delete();

        foreach (var result in new[] { get, put, delete })
        {
            Body<ProblemDetails>(result, 503).Detail.ShouldNotBeNullOrWhiteSpace();
        }

        unreadable.Writes.ShouldBe(0);
    }

    private sealed class UnreadableStore : IPwaSettingsStore
    {
        public int Writes { get; private set; }

        public PwaStoredSettings Read(out bool read)
        {
            read = false;
            return new PwaStoredSettings();
        }

        public PwaSaveResult TrySave(PwaStoredSettings document, long expectedRevision)
        {
            Writes++;
            return new PwaSaveResult(false, 1);
        }

        public void Reset() => Writes++;
    }

    private sealed class StaticOptionsMonitor(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;
        public PwaOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Calls++;
            return new(new NotFoundHandler());
        }

        private sealed class NotFoundHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
