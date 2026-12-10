using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Core.Web;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// An Umbraco content node as the offline page: what is accepted, what is ignored, and what reaches
/// the worker. Real nodes are created from a document type this class adds on first use. The type has
/// no template, which is enough because only the URL and the published state are asked of the node.
/// </summary>
[Collection(UmbracoCollection.Name)]
public class PwaOfflinePageTests : IDisposable
{
    private const string TypeAlias = "pwaOfflineTest";

    private readonly UmbracoSiteFixture _site;
    private readonly IPwaSettingsStore _store;
    private readonly IContentService _content;
    private readonly List<Guid> _created = [];

    public PwaOfflinePageTests(UmbracoSiteFixture site)
    {
        _site = site;
        _store = site.Resolve<IPwaSettingsStore>();
        _content = site.Resolve<IContentService>();
        _store.Reset();
        EnsureType();
    }

    public void Dispose()
    {
        _store.Reset();
        foreach (var key in _created)
        {
            if (_content.GetById(key) is { } node) _content.Delete(node);
        }
    }

    private void EnsureType()
    {
        var types = _site.Resolve<IContentTypeService>();
        if (types.Get(TypeAlias) is not null) return;

        var type = new ContentType(_site.Resolve<IShortStringHelper>(), -1)
        {
            Alias = TypeAlias,
            Name = "PWA offline test",
            AllowedAsRoot = true,
        };
        types.CreateAsync(type, Constants.Security.SuperUserKey).GetAwaiter().GetResult().Success.ShouldBeTrue();
    }

    private IContent Node(bool published = true)
    {
        var node = _content.Create($"Offline {Guid.NewGuid():N}"[..16], -1, TypeAlias);
        _content.Save(node);
        _created.Add(node.Key);
        if (published) _content.Publish(node, ["*"]).Success.ShouldBeTrue();
        return node;
    }

    private IContent Trashed()
    {
        var node = Node();
        _content.MoveToRecycleBin(node);
        return _content.GetById(node.Key)!;
    }

    private IContent Reload(IContent node) => _content.GetById(node.Key)!;

    private IPwaOfflinePageResolver Resolver => _site.Resolve<IPwaOfflinePageResolver>();

    // The real resolver, with Umbraco's public access service replaced by one that protects the given ids.
    private IPwaOfflinePageResolver ResolverProtecting(params IContent[] protectedNodes)
    {
        var services = new ServiceCollection()
            .AddSingleton(_content)
            .AddSingleton(_site.Resolve<IPublishedUrlProvider>())
            .AddSingleton(_site.Resolve<IUmbracoContextFactory>())
            .AddSingleton<IPublicAccessService>(new StubPublicAccess(protectedNodes.Select(n => n.Id.ToString()).ToArray()))
            .BuildServiceProvider();

        return new PwaOfflinePageResolver(
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PwaOfflinePageResolver>.Instance);
    }

    private PwaSettingsValidator ValidatorFor(IPwaOfflinePageResolver resolver) =>
        new(
            _site.Resolve<IOptionsMonitor<PwaOptions>>(),
            _site.Resolve<PwaConfiguredManifest>(),
            _site.Resolve<PwaReadinessService>(),
            resolver);

    private PwaSettingsController ControllerFor(IPwaOfflinePageResolver resolver)
    {
        var services = new ServiceCollection()
            .AddSingleton(_store)
            .AddSingleton(_site.Resolve<IOptionsMonitor<PwaOptions>>())
            .AddSingleton(ValidatorFor(resolver))
            .AddSingleton(resolver)
            .BuildServiceProvider();

        return new PwaSettingsController(services) { ControllerContext = Context() };
    }

    private PwaSettingsController Controller() => ControllerFor(Resolver);

    private static ControllerContext Context()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("example.test");
        return new ControllerContext { HttpContext = http };
    }

    private static T Body<T>(IActionResult result, int status) where T : class
    {
        var objectResult = result.ShouldBeAssignableTo<ObjectResult>();
        objectResult.StatusCode.ShouldBe(status);
        return objectResult.Value.ShouldBeOfType<T>();
    }

    private PwaSettingsView Get() => Body<PwaSettingsView>(Controller().Get(), 200);

    private static Task<IActionResult> Put(PwaSettingsController controller, long revision, Guid? key, bool offlineGiven = true) =>
        controller.Put(new PwaSettingsSaveRequest
        {
            Revision = revision,
            Manifest = new PwaManifestSettings { ThemeColor = "#123456" },
            OfflinePage = offlineGiven ? new PwaOfflinePageSettings { DocumentKey = key } : null,
        }, CancellationToken.None);

    private void Choose(IContent node) =>
        _store.TrySave(
            new PwaStoredSettings { OfflinePage = new PwaStoredOfflinePage { DocumentKey = node.Key } },
            _store.Read().Revision).Conflict.ShouldBeFalse();

    private async Task<string> WorkerAsync() => await _site.Client.GetStringAsync("/sw.js");

    private static string FallbackLine(string url) => $"const NAV_FALLBACK = \"{url}\";";

    private async Task WaitForWorker(Func<string, bool> condition)
    {
        var worker = await WorkerAsync();
        for (var i = 0; i < 100 && !condition(worker); i++)
        {
            await Task.Delay(100);
            worker = await WorkerAsync();
        }

        condition(worker).ShouldBeTrue("the worker never reached the expected state");
    }

    private async Task WaitForPage(IContent node)
    {
        for (var i = 0; i < 100 && !Resolver.Resolve(node.Key).Resolved; i++) await Task.Delay(100);
        Resolver.Resolve(node.Key).Resolved.ShouldBeTrue();
    }

    private static PwaOptions Configured() => new() { ServiceWorker = { NavigationFallback = "/configured" } };

    private PwaSettingsOverlay OverlayFor(IPwaOfflinePageResolver resolver, Guid? key) =>
        new(
            new FixedStore(new PwaStoredSettings
            {
                OfflinePage = key is { } k ? new PwaStoredOfflinePage { DocumentKey = k } : null,
            }),
            new PwaOptionsChangeTokenSource(),
            new PwaConfiguredManifest(),
            resolver);

    // Validation

    [Fact]
    public async Task A_published_public_page_is_accepted_as_the_offline_page()
    {
        var page = Node();
        await WaitForPage(page);

        ValidatorFor(Resolver).OfflinePageError(page.Key).ShouldBeNull();
        ValidatorFor(Resolver).OfflinePageError(null).ShouldBeNull();
    }

    [Fact]
    public async Task A_key_that_matches_no_page_is_refused_on_offlinePage_beside_an_accepted_one()
    {
        var page = Node();
        await WaitForPage(page);
        var validator = ValidatorFor(Resolver);

        validator.OfflinePageError(page.Key).ShouldBeNull();
        var error = validator.OfflinePageError(Guid.NewGuid());

        error.ShouldNotBeNull();
        error.Field.ShouldBe("offlinePage");
        error.Message.ShouldContain("no longer exists");
    }

    [Fact]
    public async Task An_unpublished_page_is_refused_on_offlinePage_beside_an_accepted_one()
    {
        var page = Node();
        await WaitForPage(page);
        var draft = Node(published: false);
        var validator = ValidatorFor(Resolver);

        validator.OfflinePageError(page.Key).ShouldBeNull();
        var error = validator.OfflinePageError(draft.Key);

        error.ShouldNotBeNull();
        error.Field.ShouldBe("offlinePage");
        error.Message.ShouldContain("not published");
    }

    [Fact]
    public async Task A_trashed_page_is_refused_on_offlinePage_beside_an_accepted_one()
    {
        var page = Node();
        await WaitForPage(page);
        var trashed = Trashed();
        var validator = ValidatorFor(Resolver);

        validator.OfflinePageError(page.Key).ShouldBeNull();
        var error = validator.OfflinePageError(trashed.Key);

        error.ShouldNotBeNull();
        error.Field.ShouldBe("offlinePage");
        error.Message.ShouldContain("recycle bin");
    }

    [Fact]
    public async Task A_protected_page_is_refused_on_offlinePage_beside_an_accepted_one()
    {
        var open = Node();
        var closed = Node();
        await WaitForPage(open);
        var validator = ValidatorFor(ResolverProtecting(closed));

        validator.OfflinePageError(open.Key).ShouldBeNull();
        var error = validator.OfflinePageError(closed.Key);

        error.ShouldNotBeNull();
        error.Field.ShouldBe("offlinePage");
        error.Message.ShouldContain("protected");
    }

    // Resolving into options

    [Fact]
    public async Task A_stored_key_becomes_the_navigation_fallback_and_its_assets_are_precached()
    {
        var page = Node();
        await WaitForPage(page);
        var options = Configured();

        OverlayFor(Resolver, page.Key).PostConfigure(null, options);

        options.ServiceWorker.NavigationFallback.ShouldBe(Resolver.Resolve(page.Key).Url);
        options.ServiceWorker.NavigationFallback.ShouldStartWith("/");
        options.ServiceWorker.PrecacheFallbackAssets.ShouldBeTrue();
    }

    [Fact]
    public async Task Keys_that_are_unknown_unpublished_trashed_or_protected_are_ignored_beside_one_that_applies()
    {
        var open = Node();
        var closed = Node();
        var draft = Node(published: false);
        var trashed = Trashed();
        await WaitForPage(open);

        var applied = Configured();
        OverlayFor(ResolverProtecting(closed), open.Key).PostConfigure(null, applied);
        applied.ServiceWorker.NavigationFallback.ShouldNotBe("/configured");

        foreach (var key in new[] { Guid.NewGuid(), draft.Key, trashed.Key, closed.Key })
        {
            var options = Configured();
            OverlayFor(ResolverProtecting(closed), key).PostConfigure(null, options);

            options.ServiceWorker.NavigationFallback.ShouldBe("/configured");
            options.ServiceWorker.PrecacheFallbackAssets.ShouldBeFalse();
        }
    }

    [Fact]
    public void Nothing_stored_leaves_the_service_worker_options_as_they_were()
    {
        var options = Configured();

        OverlayFor(Resolver, null).PostConfigure(null, options);

        options.ServiceWorker.NavigationFallback.ShouldBe("/configured");
        options.ServiceWorker.PrecacheFallbackAssets.ShouldBeFalse();
    }

    // The worker

    [Fact]
    public async Task With_nothing_stored_the_worker_is_the_one_appsettings_alone_produce()
    {
        var configured = _site.Resolve<IConfiguration>()
            .GetSection(PwaOptions.SectionName).Get<PwaOptions>() ?? new PwaOptions();
        var expected = new PwaAssetGenerator(new FixedMonitor(configured)).ServiceWorker();

        var served = await WorkerAsync();

        served.ShouldBe(expected);
        served.ShouldNotContain("precacheFallbackAssets");
        served.ShouldNotContain("fallbackAssetUrls");
        served.ShouldContain("return caches.open(SHELL).then((c) => c.put(NAV_FALLBACK, repaired));");
    }

    [Fact]
    public async Task A_stored_key_reaches_the_worker_as_the_fallback_url_with_no_restart()
    {
        var page = Node();
        await WaitForPage(page);
        var url = Resolver.Resolve(page.Key).Url!;

        Choose(page);

        await WaitForWorker(w => w.Contains(FallbackLine(url)));
        (await WorkerAsync()).ShouldContain("precacheFallbackAssets(html)");
    }

    [Fact]
    public async Task Renaming_the_page_changes_the_worker()
    {
        var page = Node();
        await WaitForPage(page);
        var before = Resolver.Resolve(page.Key).Url!;
        Choose(page);
        await WaitForWorker(w => w.Contains(FallbackLine(before)));

        var node = Reload(page);
        node.Name = $"Renamed {Guid.NewGuid():N}"[..16];
        _content.Save(node);
        _content.Publish(node, ["*"]).Success.ShouldBeTrue();

        await WaitForWorker(w => !w.Contains(FallbackLine(before)) && w.Contains("precacheFallbackAssets(html)"));
        var after = Resolver.Resolve(page.Key).Url!;
        after.ShouldNotBe(before);
        (await WorkerAsync()).ShouldContain(FallbackLine(after));
    }

    [Theory]
    [InlineData("unpublish")]
    [InlineData("trash")]
    [InlineData("delete")]
    public async Task A_page_that_goes_away_puts_the_worker_back_on_the_default(string how)
    {
        var page = Node();
        await WaitForPage(page);
        var url = Resolver.Resolve(page.Key).Url!;
        Choose(page);
        await WaitForWorker(w => w.Contains(FallbackLine(url)));

        var node = Reload(page);
        switch (how)
        {
            case "unpublish":
                _site.Resolve<IContentPublishingService>()
                    .UnpublishAsync(node.Key, null, Constants.Security.SuperUserKey).GetAwaiter().GetResult();
                break;
            case "trash":
                _content.MoveToRecycleBin(node);
                break;
            default:
                _content.Delete(node);
                break;
        }

        await WaitForWorker(w => !w.Contains(FallbackLine(url)));
        var worker = await WorkerAsync();
        worker.ShouldContain(FallbackLine("/"));
        worker.ShouldNotContain("precacheFallbackAssets");
    }

    [Fact]
    public async Task A_notification_about_another_page_does_not_rebuild_the_options()
    {
        var page = Node();
        await WaitForPage(page);
        Choose(page);
        // Lets the second rebuild a change to the chosen page schedules, left over from earlier
        // tests, finish before the options are captured.
        await Task.Delay(TimeSpan.FromSeconds(3));
        var monitor = _site.Resolve<IOptionsMonitor<PwaOptions>>();
        var before = monitor.CurrentValue;

        Node();
        await Task.Delay(TimeSpan.FromSeconds(4));

        ReferenceEquals(monitor.CurrentValue, before).ShouldBeTrue();
    }

    [Fact]
    public void A_notification_about_a_page_above_the_chosen_one_rebuilds_the_options()
    {
        var ancestor = Node();
        var source = new PwaOptionsChangeTokenSource();
        var watch = new PwaOfflinePageWatch(source, _site.Resolve<DistributedCache>(), NullLogger<PwaOfflinePageWatch>.Instance);
        var token = source.GetChangeToken();

        watch.Watch(Guid.NewGuid(), [ancestor.Id]);
        watch.Concerns([ancestor]).ShouldBeTrue();
        watch.Concerns([Node()]).ShouldBeFalse();
        watch.Changed([ancestor]);

        token.HasChanged.ShouldBeTrue();
    }

    // The API

    [Fact]
    public void Get_with_no_offline_page_has_a_null_key_name_and_url_and_is_not_resolved()
    {
        var view = Get().OfflinePage;

        view.DocumentKey.ShouldBeNull();
        view.Name.ShouldBeNull();
        view.Url.ShouldBeNull();
        view.Resolved.ShouldBeFalse();
    }

    [Fact]
    public async Task Get_shows_the_chosen_page_by_name_and_url()
    {
        var page = Node();
        await WaitForPage(page);
        Choose(page);

        var view = Get().OfflinePage;

        view.DocumentKey.ShouldBe(page.Key);
        view.Name.ShouldBe(page.Name);
        view.Url.ShouldBe(Resolver.Resolve(page.Key).Url);
        view.Resolved.ShouldBeTrue();
    }

    [Fact]
    public void Get_keeps_the_key_but_has_no_name_or_url_when_the_page_cannot_be_used()
    {
        var draft = Node(published: false);
        Choose(draft);

        var view = Get().OfflinePage;

        view.DocumentKey.ShouldBe(draft.Key);
        view.Name.ShouldBeNull();
        view.Url.ShouldBeNull();
        view.Resolved.ShouldBeFalse();
    }

    [Fact]
    public async Task Put_with_a_public_page_saves_its_key()
    {
        var page = Node();
        await WaitForPage(page);

        var saved = Body<PwaSettingsSaveResult>(await Put(Controller(), Get().Revision, page.Key), 200);

        saved.Revision.ShouldBeGreaterThan(0);
        _store.Read().OfflinePage!.DocumentKey.ShouldBe(page.Key);
        Get().OfflinePage.Resolved.ShouldBeTrue();
    }

    [Fact]
    public async Task Put_with_a_page_that_cannot_be_used_is_a_400_on_offlinePage_and_writes_nothing()
    {
        var open = Node();
        var closed = Node();
        var draft = Node(published: false);
        var trashed = Trashed();
        await WaitForPage(open);
        var before = Get().Revision;

        foreach (var (controller, key) in new (PwaSettingsController, Guid)[]
        {
            (Controller(), Guid.NewGuid()),
            (Controller(), draft.Key),
            (Controller(), trashed.Key),
            (ControllerFor(ResolverProtecting(closed)), closed.Key),
        })
        {
            var errors = Body<PwaSettingsErrors>(await Put(controller, before, key), 400);
            errors.Errors.ShouldContain(e => e.Field == "offlinePage" && e.Message.Length > 0);
        }

        _store.Read().Revision.ShouldBe(before);
        _store.Read().OfflinePage.ShouldBeNull();

        Body<PwaSettingsSaveResult>(await Put(ControllerFor(ResolverProtecting(closed)), before, open.Key), 200);
    }

    [Fact]
    public async Task An_older_client_that_sends_only_a_manifest_leaves_the_stored_offline_page_alone()
    {
        var page = Node();
        await WaitForPage(page);
        Body<PwaSettingsSaveResult>(await Put(Controller(), Get().Revision, page.Key), 200);

        var result = await Put(Controller(), Get().Revision, null, offlineGiven: false);

        Body<PwaSettingsSaveResult>(result, 200);
        _store.Read().OfflinePage!.DocumentKey.ShouldBe(page.Key);
        Get().OfflinePage.DocumentKey.ShouldBe(page.Key);
    }

    [Fact]
    public async Task A_save_that_leaves_the_offline_page_out_does_not_check_the_stored_one_again()
    {
        var page = Node();
        await WaitForPage(page);
        Body<PwaSettingsSaveResult>(await Put(Controller(), Get().Revision, page.Key), 200);
        _site.Resolve<IContentPublishingService>()
            .UnpublishAsync(page.Key, null, Constants.Security.SuperUserKey).GetAwaiter().GetResult();

        Body<PwaSettingsSaveResult>(await Put(Controller(), Get().Revision, null, offlineGiven: false), 200);

        _store.Read().OfflinePage!.DocumentKey.ShouldBe(page.Key);
    }

    [Fact]
    public async Task Put_with_an_offline_page_whose_key_is_null_clears_it()
    {
        var page = Node();
        await WaitForPage(page);
        Body<PwaSettingsSaveResult>(await Put(Controller(), Get().Revision, page.Key), 200);

        Body<PwaSettingsSaveResult>(await Put(Controller(), Get().Revision, null), 200);

        _store.Read().OfflinePage.ShouldBeNull();
        Get().OfflinePage.DocumentKey.ShouldBeNull();
    }

    [Fact]
    public async Task Delete_clears_the_offline_page_with_everything_else()
    {
        var page = Node();
        await WaitForPage(page);
        Body<PwaSettingsSaveResult>(await Put(Controller(), Get().Revision, page.Key), 200);

        Body<PwaSettingsRevision>(Controller().Delete(), 200);

        _store.Read().OfflinePage.ShouldBeNull();
        Get().OfflinePage.DocumentKey.ShouldBeNull();
    }

    [Fact]
    public void A_row_with_no_offline_page_is_stored_without_the_property()
    {
        _store.TrySave(new PwaStoredSettings { Manifest = new PwaStoredManifest { Name = "Saved" } }, _store.Read().Revision);

        _site.Resolve<IKeyValueService>().GetValue(PwaSettingsStore.Key)!.ShouldNotContain("offlinePage");
    }

    [Fact]
    public void An_offline_page_with_an_empty_key_is_read_as_none()
    {
        _site.Resolve<IKeyValueService>().SetValue(
            PwaSettingsStore.Key,
            "{\"revision\":4,\"manifest\":{},\"offlinePage\":{\"documentKey\":\"00000000-0000-0000-0000-000000000000\"}}");

        _store.Read().OfflinePage.ShouldBeNull();
    }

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

    private sealed class FixedMonitor(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;
        public PwaOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }
}
