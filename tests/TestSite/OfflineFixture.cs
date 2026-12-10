using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Web.Common.Controllers;

// Renders the offline fixture node without a template, which this host does not have. Umbraco hands
// a request for a node of type pwaOfflineFixture to the controller of the same name.
public class PwaOfflineFixtureController : RenderController
{
    public const string Html =
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>Offline fixture page</title>"
        + "<link rel=\"stylesheet\" href=\"/offline-fixture.css\"></head>"
        + "<body><h1 id=\"offline-fixture\">Offline from content</h1></body></html>";

    public PwaOfflineFixtureController(
        ILogger<RenderController> logger,
        ICompositeViewEngine compositeViewEngine,
        IUmbracoContextAccessor umbracoContextAccessor)
        : base(logger, compositeViewEngine, umbracoContextAccessor)
    {
    }

    public override IActionResult Index() => Content(Html, "text/html; charset=utf-8");
}

// Hooks for the browser tests that need a real content node as the offline page. Mapped only when
// PwaTestSite:OfflineHooks is true, which the browser fixture sets and the public demo never does.
// They write the stored settings row directly because the settings API needs a backoffice token.
public static class OfflineFixtureHooks
{
    private const string TypeAlias = "pwaOfflineFixture";
    private const string SettingsKey = "BaryoDevPwa:Settings";
    private static readonly Guid SettingsRefresher = new("7e3c9a52-4b1d-4f6e-9a0c-5d2b8e61f3a7");
    private static readonly Uri Local = new("http://localhost/");
    private static Guid _node;

    public static void Map(WebApplication app)
    {
        app.MapPost("/test-offline/pick", async (
            IContentTypeService types,
            IContentService content,
            IShortStringHelper shortStrings,
            IPublishedUrlProvider urls,
            IUmbracoContextFactory contexts,
            IKeyValueService keyValues,
            CacheRefresherCollection refreshers) =>
        {
            if (types.Get(TypeAlias) is null)
            {
                var type = new ContentType(shortStrings, -1)
                {
                    Alias = TypeAlias,
                    Name = "PWA offline fixture",
                    AllowedAsRoot = true,
                };
                await types.CreateAsync(type, Constants.Security.SuperUserKey);
            }

            var node = _node == Guid.Empty ? null : content.GetById(_node);
            if (node is null)
            {
                node = content.Create("Offline fixture", -1, TypeAlias);
                content.Save(node);
                _node = node.Key;
            }

            if (!node.Published) content.Publish(node, ["*"]);

            var url = "#";
            for (var i = 0; i < 50 && url == "#"; i++)
            {
                using (contexts.EnsureUmbracoContext())
                {
                    url = urls.GetUrl(node.Key, UrlMode.Relative, null, Local);
                }

                if (url == "#") await Task.Delay(100);
            }

            Write(keyValues, refreshers, new { revision = DateTime.UtcNow.Ticks, manifest = new { }, offlinePage = new { documentKey = node.Key } });
            return Results.Json(new { key = node.Key, url });
        });

        app.MapPost("/test-offline/clear", (IKeyValueService keyValues, CacheRefresherCollection refreshers) =>
        {
            Write(keyValues, refreshers, new { revision = DateTime.UtcNow.Ticks, manifest = new { } });
            return Results.Ok();
        });
    }

    private static void Write(IKeyValueService keyValues, CacheRefresherCollection refreshers, object document)
    {
        keyValues.SetValue(SettingsKey, JsonSerializer.Serialize(document, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        refreshers[SettingsRefresher]!.RefreshAll();
    }
}
