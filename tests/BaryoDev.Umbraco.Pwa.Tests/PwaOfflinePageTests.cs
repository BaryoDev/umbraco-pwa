using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.ContentEditing;
using Umbraco.Cms.Core.Models.ContentPublishing;
using Umbraco.Cms.Core.Models.Entities;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Scoping;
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
    private readonly IEntityService _entities;
    private readonly IContentEditingService _editing;
    private readonly IContentPublishingService _publishing;
    private readonly List<Guid> _created = [];

    public PwaOfflinePageTests(UmbracoSiteFixture site)
    {
        _site = site;
        _store = site.Resolve<IPwaSettingsStore>();
        _entities = site.Resolve<IEntityService>();
        _editing = site.Resolve<IContentEditingService>();
        _publishing = site.Resolve<IContentPublishingService>();
        _store.Reset();
        EnsureType();
        EnsureHome();
    }

    private static Guid _home;

    // The first root page answers at "/", which is also the default fallback. A root that stays
    // keeps every page a test makes on a URL of its own.
    private void EnsureHome()
    {
        if (_home != Guid.Empty && _entities.Get(_home, UmbracoObjectTypes.Document) is not null) return;

        var created = Run(_editing.CreateAsync(
            new ContentCreateModel
            {
                ContentTypeKey = _site.Resolve<IContentTypeService>().Get(TypeAlias)!.Key,
                ParentKey = null,
                Variants = Named("Offline home"),
                Properties = [],
            },
            Constants.Security.SuperUserKey));
        created.Success.ShouldBeTrue();
        _home = created.Result.Content!.Key;
        PublishNode(_home);
    }

    public void Dispose()
    {
        _store.Reset();
        foreach (var key in _created)
        {
            if (_entities.Get(key, UmbracoObjectTypes.Document) is not null)
            {
                Run(_editing.DeleteAsync(key, Constants.Security.SuperUserKey));
            }
        }
    }

    private void EnsureType()
    {
        var types = _site.Resolve<IContentTypeService>();
        if (types.Get(TypeAlias) is null)
        {
            var type = new ContentType(_site.Resolve<IShortStringHelper>(), -1)
            {
                Alias = TypeAlias,
                Name = "PWA offline test",
                AllowedAsRoot = true,
            };
            types.CreateAsync(type, Constants.Security.SuperUserKey).GetAwaiter().GetResult().Success.ShouldBeTrue();
        }

        // Pages of this type can sit under each other, for the tests that need a parent, and carry
        // a text property a republish can change without changing the URL.
        var saved = types.Get(TypeAlias)!;
        var hasBody = saved.PropertyTypes.Any(p => p.Alias == "body");
        var nests = saved.AllowedContentTypes?.Any(t => t.Key == saved.Key) == true;
        if (hasBody && nests) return;

        if (!hasBody)
        {
            var textstring = _site.Resolve<IDataTypeService>().GetAsync(Constants.DataTypes.Guids.TextstringGuid)
                .GetAwaiter().GetResult();
            saved.AddPropertyType(
                new PropertyType(_site.Resolve<IShortStringHelper>(), textstring!, "body") { Name = "Body" },
                "content",
                "Content");
        }

        if (!nests) saved.AllowedContentTypes = [new ContentTypeSort(saved.Key, 0, TypeAlias)];
        types.UpdateAsync(saved, Constants.Security.SuperUserKey).GetAwaiter().GetResult().Success.ShouldBeTrue();
    }

    // Content is written through the editing and publishing services and read through the entity
    // service, the members that are the same in Umbraco 16, 17 and 18.
    private static T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static VariantModel[] Named(string name) => [new VariantModel { Name = name }];

    private void PublishNode(Guid key) =>
        Run(_publishing.PublishAsync(key, [new CulturePublishScheduleModel { Culture = "*" }], Constants.Security.SuperUserKey))
            .Success.ShouldBeTrue();

    private void UnpublishNode(Guid key) =>
        Run(_publishing.UnpublishAsync(key, null, Constants.Security.SuperUserKey)).Success.ShouldBeTrue();

    private IEntitySlim Node(bool published = true)
    {
        var created = Run(_editing.CreateAsync(
            new ContentCreateModel
            {
                ContentTypeKey = _site.Resolve<IContentTypeService>().Get(TypeAlias)!.Key,
                ParentKey = null,
                Variants = Named($"Offline {Guid.NewGuid():N}"[..16]),
                Properties = [],
            },
            Constants.Security.SuperUserKey));
        created.Success.ShouldBeTrue();

        var key = created.Result.Content!.Key;
        _created.Add(key);
        if (published) PublishNode(key);
        return Reload(key);
    }

    private IEntitySlim Trashed()
    {
        var node = Node();
        Run(_editing.MoveToRecycleBinAsync(node.Key, Constants.Security.SuperUserKey)).Success.ShouldBeTrue();
        return Reload(node.Key);
    }

    private IEntitySlim Reload(Guid key) => _entities.Get(key, UmbracoObjectTypes.Document)!;

    private IEntitySlim Reload(IEntitySlim node) => Reload(node.Key);

    private IPwaOfflinePageResolver Resolver => _site.Resolve<IPwaOfflinePageResolver>();

    // The real resolver, with Umbraco's public access service replaced by one that protects the given ids.
    private IPwaOfflinePageResolver ResolverProtecting(params IEntitySlim[] protectedNodes)
    {
        var services = new ServiceCollection()
            .AddSingleton(_entities)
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

    private void Choose(IEntitySlim node) =>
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

        condition(worker).ShouldBeTrue(
            "the worker never reached the expected state: " +
            worker.Split('\n').FirstOrDefault(l => l.Contains("NAV_FALLBACK =")));
    }

    private async Task WaitForPage(IEntitySlim node)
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
    public async Task A_published_page_resolves_with_its_name_and_url()
    {
        var page = Node();
        await WaitForPage(page);

        var resolved = Resolver.Resolve(page.Key);

        resolved.Resolved.ShouldBeTrue();
        resolved.Problem.ShouldBeNull();
        resolved.Name.ShouldBe(page.Name);
        resolved.Url.ShouldNotBeNullOrWhiteSpace();
        resolved.Url.ShouldStartWith("/");
        resolved.Url.ShouldNotBe("#");
    }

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
        (await WorkerAsync()).ShouldContain("precacheFallbackAssets(copy)");
    }

    [Fact]
    public async Task Renaming_the_page_changes_the_worker()
    {
        var page = Node();
        await WaitForPage(page);
        var before = Resolver.Resolve(page.Key).Url!;
        Choose(page);
        await WaitForWorker(w => w.Contains(FallbackLine(before)));

        Run(_editing.UpdateAsync(
            page.Key,
            new ContentUpdateModel { Variants = Named($"Renamed {Guid.NewGuid():N}"[..16]), Properties = [] },
            Constants.Security.SuperUserKey)).Success.ShouldBeTrue();
        PublishNode(page.Key);

        await WaitForWorker(w => !w.Contains(FallbackLine(before)) && w.Contains("precacheFallbackAssets(copy)"));
        var after = Resolver.Resolve(page.Key).Url!;
        after.ShouldNotBe(before);
        (await WorkerAsync()).ShouldContain(FallbackLine(after));
    }

    private static string RevisionLine(string worker) =>
        worker.Split('\n').FirstOrDefault(l => l.StartsWith("const NAV_FALLBACK_REV")) ?? "";

    [Fact]
    public async Task Republishing_the_page_at_the_same_url_changes_the_worker()
    {
        var page = Node();
        await WaitForPage(page);
        var url = Resolver.Resolve(page.Key).Url!;
        Choose(page);
        await WaitForWorker(w => w.Contains(FallbackLine(url)) && RevisionLine(w).Length > 0);
        var before = RevisionLine(await WorkerAsync());

        Run(_editing.UpdateAsync(
            page.Key,
            new ContentUpdateModel
            {
                Variants = Named(page.Name!),
                Properties = [new PropertyValueModel { Alias = "body", Value = $"Changed {Guid.NewGuid():N}" }],
            },
            Constants.Security.SuperUserKey)).Success.ShouldBeTrue();
        PublishNode(page.Key);

        await WaitForWorker(w => RevisionLine(w).Length > 0 && RevisionLine(w) != before);
        (await WorkerAsync()).ShouldContain(FallbackLine(url));
    }

    [Fact]
    public async Task A_page_under_a_hostname_is_refused_with_a_reason_and_a_relative_one_is_accepted()
    {
        var page = Node();
        await WaitForPage(page);

        var absolute = PwaOfflinePageResolver.Judge("https://example.test/offline", page.Name, [page.Id], page.UpdateDate);
        var relative = PwaOfflinePageResolver.Judge("/offline", page.Name, [page.Id], page.UpdateDate);

        absolute.Resolved.ShouldBeFalse();
        absolute.Problem.ShouldContain("hostname");
        absolute.Problem.ShouldContain("relative URL");
        PwaOfflinePageResolver.Judge("//example.test/offline", page.Name, [page.Id], page.UpdateDate).Resolved.ShouldBeFalse();
        relative.Resolved.ShouldBeTrue();
        relative.Updated.ShouldBe(page.UpdateDate);
    }

    [Fact]
    public async Task A_lookup_that_failed_is_tried_once_more_and_never_in_a_loop()
    {
        var source = new PwaOptionsChangeTokenSource();
        var fired = 0;
        using var _ = ChangeToken.OnChange(source.GetChangeToken, () => Interlocked.Increment(ref fired));
        var overlay = new PwaSettingsOverlay(
            new FixedStore(new PwaStoredSettings { OfflinePage = new PwaStoredOfflinePage { DocumentKey = Guid.NewGuid() } }),
            source,
            new PwaConfiguredManifest(),
            new FailingResolver(),
            WatchOver(source));

        overlay.PostConfigure(null, Configured());
        Volatile.Read(ref fired).ShouldBe(0);
        await Task.Delay(TimeSpan.FromSeconds(4));
        Volatile.Read(ref fired).ShouldBe(1);

        overlay.PostConfigure(null, Configured());
        await Task.Delay(TimeSpan.FromSeconds(4));
        Volatile.Read(ref fired).ShouldBe(1);
    }

    [Fact]
    public void A_domain_or_language_change_rebuilds_only_when_a_content_page_is_chosen()
    {
        var source = new PwaOptionsChangeTokenSource();
        var watch = WatchOver(source);
        var token = source.GetChangeToken();

        watch.SettingsChanged();
        token.HasChanged.ShouldBeFalse();

        watch.Watch(Guid.NewGuid(), []);
        watch.SettingsChanged();
        token.HasChanged.ShouldBeTrue();
    }

    private sealed class FailingResolver : IPwaOfflinePageResolver
    {
        public PwaOfflinePage Resolve(Guid documentKey) =>
            new(false, null, null, "That page could not be checked just now.", [], null, true);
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
        url.ShouldNotBe("/");
        Choose(page);
        await WaitForWorker(w => w.Contains(FallbackLine(url)));

        switch (how)
        {
            case "unpublish":
                UnpublishNode(page.Key);
                break;
            case "trash":
                Run(_editing.MoveToRecycleBinAsync(page.Key, Constants.Security.SuperUserKey)).Success.ShouldBeTrue();
                break;
            default:
                Run(_editing.DeleteAsync(page.Key, Constants.Security.SuperUserKey)).Success.ShouldBeTrue();
                break;
        }

        for (var i = 0; i < 50 && Resolver.Resolve(page.Key).Resolved; i++) await Task.Delay(100);
        var gone = Resolver.Resolve(page.Key);
        gone.Resolved.ShouldBeFalse($"the page still resolves to {gone.Url}");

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
        var watch = WatchOver(source);
        var token = source.GetChangeToken();

        watch.Watch(Guid.NewGuid(), [ancestor.Id]);
        watch.Concerns([ancestor]).ShouldBeTrue();
        watch.Concerns([Node()]).ShouldBeFalse();
        watch.Changed([ancestor]);

        token.HasChanged.ShouldBeTrue();
    }

    private PwaOptionsRebuilder RebuilderOver(PwaOptionsChangeTokenSource source) =>
        new(source, _site.Resolve<IHostApplicationLifetime>(), NullLogger<PwaOptionsRebuilder>.Instance);

    private PwaOfflinePageWatch WatchOver(PwaOptionsChangeTokenSource source) =>
        new(RebuilderOver(source), _site.Resolve<DistributedCache>(), NullLogger<PwaOfflinePageWatch>.Instance);

    [Fact]
    public async Task A_burst_of_changes_gets_one_delayed_rebuild_after_its_immediate_ones()
    {
        var source = new PwaOptionsChangeTokenSource();
        var rebuilder = RebuilderOver(source);
        var fired = 0;
        using var _ = ChangeToken.OnChange(source.GetChangeToken, () => Interlocked.Increment(ref fired));

        rebuilder.RebuildNowAndAgain();
        rebuilder.RebuildNowAndAgain();
        rebuilder.RebuildNowAndAgain();
        Volatile.Read(ref fired).ShouldBe(3);

        await Task.Delay(TimeSpan.FromSeconds(4));

        Volatile.Read(ref fired).ShouldBe(4);
    }

    [Fact]
    public void An_access_entry_on_the_chosen_page_or_above_it_concerns_the_watch_and_one_elsewhere_does_not()
    {
        var parent = Node();
        var other = Node();
        var watch = WatchOver(new PwaOptionsChangeTokenSource());
        watch.Watch(Guid.NewGuid(), [parent.Id, -1]);

        watch.ConcernsAccess([EntryFor(parent, other)]).ShouldBeTrue();
        watch.ConcernsAccess([EntryFor(other, parent)]).ShouldBeFalse();
    }

    private PublicAccessEntry EntryFor(IEntitySlim protectedNode, IEntitySlim loginNode)
    {
        var content = _site.Resolve<IContentService>();
        var protectedContent = content.GetById(protectedNode.Key)!;
        var login = content.GetById(loginNode.Key)!;
        return new PublicAccessEntry(
            protectedContent,
            login,
            login,
            [new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "pwa-members" }]);
    }

    private IEntitySlim Child(IEntitySlim parent)
    {
        var created = Run(_editing.CreateAsync(
            new ContentCreateModel
            {
                ContentTypeKey = _site.Resolve<IContentTypeService>().Get(TypeAlias)!.Key,
                ParentKey = parent.Key,
                Variants = Named($"Child {Guid.NewGuid():N}"[..16]),
                Properties = [],
            },
            Constants.Security.SuperUserKey));
        created.Success.ShouldBeTrue();
        PublishNode(created.Result.Content!.Key);
        return Reload(created.Result.Content!.Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Protecting_the_chosen_page_or_its_parent_puts_the_worker_back_on_the_default(bool protectParent)
    {
        var parent = Node();
        var chosen = protectParent ? Child(parent) : parent;
        var login = Node();
        await WaitForPage(chosen);
        var url = Resolver.Resolve(chosen.Key).Url!;
        url.ShouldNotBe("/");
        Choose(chosen);
        await WaitForWorker(w => w.Contains(FallbackLine(url)));

        var access = _site.Resolve<IPublicAccessService>();
        var entry = EntryFor(protectParent ? parent : chosen, login);
        access.Save(entry).Success.ShouldBeTrue();
        try
        {
            await WaitForWorker(w => !w.Contains(FallbackLine(url)));
            var worker = await WorkerAsync();
            worker.ShouldContain(FallbackLine("/"));
            worker.ShouldNotContain("precacheFallbackAssets");
        }
        finally
        {
            access.Delete(entry);
        }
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
        UnpublishNode(page.Key);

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

    [Fact]
    public async Task The_secret_is_made_at_the_first_save_of_a_page_kept_after_and_never_returned()
    {
        var page = Node();
        await WaitForPage(page);
        _store.Read().RevisionSecret.ShouldBeNull();

        Choose(page);
        var secret = _store.Read().RevisionSecret;
        secret.ShouldNotBeNullOrWhiteSpace();

        _store.TrySave(
            new PwaStoredSettings
            {
                Manifest = new PwaStoredManifest { Name = "Again" },
                OfflinePage = new PwaStoredOfflinePage { DocumentKey = page.Key },
            },
            _store.Read().Revision);
        _store.Read().RevisionSecret.ShouldBe(secret);

        var view = Body<PwaSettingsView>(Controller().Get(), 200);
        System.Text.Json.JsonSerializer.Serialize(view).ShouldNotContain(secret!);

        await WaitForWorker(w => w.Contains("const NAV_FALLBACK_REV"));
        (await WorkerAsync()).ShouldNotContain(secret!);
    }

    [Fact]
    public void A_row_that_never_had_a_page_stores_no_secret()
    {
        _store.TrySave(new PwaStoredSettings { Manifest = new PwaStoredManifest { Name = "Saved" } }, _store.Read().Revision);

        _site.Resolve<IKeyValueService>().GetValue(PwaSettingsStore.Key)!.ShouldNotContain("revisionSecret");
    }

    private sealed class ResolvedResolver : IPwaOfflinePageResolver
    {
        public PwaOfflinePage Resolve(Guid documentKey) =>
            new(true, "Page", "/page", null, [1], new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc));
    }

    [Fact]
    public async Task A_build_right_after_a_change_is_unsettled_and_the_delayed_build_and_a_fresh_start_are_settled()
    {
        var source = new PwaOptionsChangeTokenSource();
        var rebuilder = RebuilderOver(source);
        var watch = new PwaOfflinePageWatch(rebuilder, _site.Resolve<DistributedCache>(), NullLogger<PwaOfflinePageWatch>.Instance);
        var overlay = new PwaSettingsOverlay(
            new FixedStore(new PwaStoredSettings
            {
                OfflinePage = new PwaStoredOfflinePage { DocumentKey = Guid.NewGuid() },
                RevisionSecret = "stored-secret",
            }),
            source,
            new PwaConfiguredManifest(),
            new ResolvedResolver(),
            watch);

        PwaServiceWorkerOptions Build()
        {
            var options = Configured();
            overlay.PostConfigure(null, options);
            return options.ServiceWorker;
        }

        Build().NavigationFallbackSettled.ShouldBeTrue();
        Build().NavigationFallbackSecret.ShouldBe("stored-secret");

        rebuilder.RebuildNowAndAgain();
        Build().NavigationFallbackSettled.ShouldBeFalse();

        await Task.Delay(TimeSpan.FromSeconds(4));
        Build().NavigationFallbackSettled.ShouldBeTrue();
    }

    [Fact]
    public void An_older_timer_callback_does_not_settle_a_newer_change()
    {
        var rebuilder = RebuilderOver(new PwaOptionsChangeTokenSource());
        var callbacks = new List<Action>();
        rebuilder.StartTimer = (_, run) =>
        {
            callbacks.Add(run);
            return new NoopDisposable();
        };

        rebuilder.RebuildNowAndAgain();
        rebuilder.RebuildNowAndAgain();
        callbacks.Count.ShouldBe(2);

        callbacks[0]();
        rebuilder.Settled.ShouldBeFalse();

        callbacks[1]();
        rebuilder.Settled.ShouldBeTrue();
    }

    [Fact]
    public void A_callback_runs_in_the_surviving_delayed_rebuild_only_once()
    {
        var rebuilder = RebuilderOver(new PwaOptionsChangeTokenSource());
        var timers = new List<Action>();
        rebuilder.StartTimer = (_, run) =>
        {
            timers.Add(run);
            return new NoopDisposable();
        };
        var runs = new List<int>();

        rebuilder.RebuildNowAndAgain(() => runs.Add(timers.Count));
        rebuilder.RebuildNowAndAgain();
        timers.Count.ShouldBe(2);

        timers[0]();
        runs.ShouldBeEmpty();

        timers[1]();
        runs.ShouldBe([2]);

        timers[1]();
        runs.Count.ShouldBe(1);
    }

    [Fact]
    public void Callbacks_of_two_calls_both_run_once()
    {
        var rebuilder = RebuilderOver(new PwaOptionsChangeTokenSource());
        var timers = new List<Action>();
        rebuilder.StartTimer = (_, run) =>
        {
            timers.Add(run);
            return new NoopDisposable();
        };
        var runs = new List<string>();

        rebuilder.RebuildNowAndAgain(() => runs.Add("first"));
        rebuilder.RebuildNowAndAgain(() => runs.Add("second"));

        timers[0]();
        runs.ShouldBeEmpty();

        timers[1]();
        runs.ShouldBe(["first", "second"]);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private async Task<string> StoreRowWithPageAndNoSecret()
    {
        var page = Node();
        await WaitForPage(page);
        _site.Resolve<IKeyValueService>().SetValue(
            PwaSettingsStore.Key,
            $"{{\"revision\":7,\"manifest\":{{}},\"offlinePage\":{{\"documentKey\":\"{page.Key}\"}}}}");
        return page.Key.ToString();
    }

    private PwaSettingsOverlay OverlayOverStore() =>
        new(_store, new PwaOptionsChangeTokenSource(), new PwaConfiguredManifest(), new ResolvedResolver(), null,
            _site.Resolve<ICoreScopeProvider>());

    [Fact]
    public async Task A_stored_page_with_no_secret_is_given_one()
    {
        await StoreRowWithPageAndNoSecret();
        _store.Read().RevisionSecret.ShouldBeNull();

        var overlay = OverlayOverStore();
        overlay.PostConfigure(null, Configured());
        await overlay.SecretWork.WaitAsync(TimeSpan.FromSeconds(30));

        var stored = _store.Read();
        stored.RevisionSecret.ShouldNotBeNullOrWhiteSpace();
        stored.Revision.ShouldBe(8);
        stored.OfflinePage.ShouldNotBeNull();
    }

    [Fact]
    public void Two_attempts_to_give_a_secret_end_with_one_value_when_the_first_save_loses()
    {
        var store = new RacingStore();
        PwaSettingsOverlay Over() => new(store, new PwaOptionsChangeTokenSource(), new PwaConfiguredManifest());

        Over().EnsureSecret();
        Over().EnsureSecret();

        store.Saves.ShouldBe(1);
        store.Document.RevisionSecret.ShouldBe("winner");
        store.Document.Revision.ShouldBe(8);
    }

    private sealed class RacingStore : IPwaSettingsStore
    {
        public int Saves;

        public PwaStoredSettings Document { get; private set; } = new()
        {
            Revision = 7,
            OfflinePage = new PwaStoredOfflinePage { DocumentKey = Guid.NewGuid() },
        };

        public PwaStoredSettings Read(out bool read)
        {
            read = true;
            return Document;
        }

        // The other server's save lands first, so the caller's compare fails.
        public PwaSaveResult TrySave(PwaStoredSettings d, long expectedRevision)
        {
            Saves++;
            Document = new PwaStoredSettings
            {
                Revision = Document.Revision + 1,
                OfflinePage = Document.OfflinePage,
                RevisionSecret = "winner",
            };
            return new PwaSaveResult(true, Document.Revision);
        }

        public void Reset() => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_worker_revision_is_not_the_constant_once_a_missing_secret_is_stored()
    {
        var key = await StoreRowWithPageAndNoSecret();
        var overlay = OverlayOverStore();

        var before = Configured();
        overlay.PostConfigure(null, before);
        before.ServiceWorker.NavigationFallbackSecret.ShouldBeNull();

        await overlay.SecretWork.WaitAsync(TimeSpan.FromSeconds(30));

        var after = Configured();
        overlay.PostConfigure(null, after);
        after.ServiceWorker.NavigationFallbackSecret.ShouldNotBeNullOrWhiteSpace();
        key.ShouldNotBeNullOrWhiteSpace();

        _site.Resolve<PwaOptionsChangeTokenSource>().Fire();
        await WaitForWorker(w => RevisionLine(w).Length > 0 && !RevisionLine(w).Contains("0000000000"));
    }

    [Fact]
    public void A_failed_lookup_keeps_the_ancestor_ids_the_watch_already_had()
    {
        var ancestor = Node();
        var key = Guid.NewGuid();
        var rebuilder = RebuilderOver(new PwaOptionsChangeTokenSource());
        rebuilder.StartTimer = (_, _) => new NoopDisposable();
        var watch = new PwaOfflinePageWatch(rebuilder, _site.Resolve<DistributedCache>(), NullLogger<PwaOfflinePageWatch>.Instance);

        watch.Watch(key, [ancestor.Id]);
        watch.Watch(key, [], failed: true);

        watch.Concerns([ancestor]).ShouldBeTrue();

        watch.Watch(key, []);
        watch.Concerns([ancestor]).ShouldBeFalse();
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
