using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.ContentEditing;
using Umbraco.Cms.Core.Models.ContentPublishing;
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
    public static string Heading = "Offline from content";
    // "" serves the page. "login" redirects away from it, "slash" and "case" redirect to the same
    // path with a different trailing slash or letter case, and "abort" drops the connection.
    public static string Mode = "";

    public static string Html(string heading) =>
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>Offline fixture page</title>"
        + "<link rel=\"stylesheet\" href=\"/offline-fixture.css\">"
        + "<link rel=\"stylesheet\" href=\"/offline-fixture-broken.css\">"
        + "<link rel=\"stylesheet\" href=\"https://cross-origin.invalid/offline-fixture-cross.css\">"
        + "<script src=\"/umbraco/offline-fixture-backoffice.js\"></script></head>"
        + "<body><h1 id=\"offline-fixture\">" + heading + "</h1></body></html>";

    public PwaOfflineFixtureController(
        ILogger<RenderController> logger,
        ICompositeViewEngine compositeViewEngine,
        IUmbracoContextAccessor umbracoContextAccessor)
        : base(logger, compositeViewEngine, umbracoContextAccessor)
    {
    }

    // A max-age page, so only a fetch that bypasses the HTTP cache sees a republished body.
    public override IActionResult Index()
    {
        var path = HttpContext.Request.Path.Value ?? "/";
        switch (Mode)
        {
            case "login":
                return Redirect("/test-offline/login");
            case "slash" when path.Length > 1 && path.EndsWith('/'):
                return Redirect(path.TrimEnd('/'));
            case "case" when path != path.ToUpperInvariant():
                return Redirect(path.ToUpperInvariant());
            case "abort":
                HttpContext.Abort();
                return new EmptyResult();
        }

        HttpContext.Response.Headers.CacheControl = "public, max-age=3600";
        return Content(Html(Heading), "text/html; charset=utf-8");
    }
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
    private static Guid _home;
    private static Guid _node;
    private static Guid _other;

    public static void Map(WebApplication app)
    {
        app.MapPost("/test-offline/pick", async (
            bool? other,
            IContentTypeService types,
            IDataTypeService dataTypes,
            IEntityService entities,
            IContentEditingService editing,
            IContentPublishingService publishing,
            IShortStringHelper shortStrings,
            IPublishedUrlProvider urls,
            IUmbracoContextFactory contexts,
            IKeyValueService keyValues,
            CacheRefresherCollection refreshers) =>
        {
            IContentType type = types.Get(TypeAlias) ?? new ContentType(shortStrings, -1)
            {
                Alias = TypeAlias,
                Name = "PWA offline fixture",
                AllowedAsRoot = true,
            };
            if (!type.PropertyTypes.Any(p => p.Alias == "body"))
            {
                var textstring = await dataTypes.GetAsync(Constants.DataTypes.Guids.TextstringGuid);
                type.AddPropertyType(new PropertyType(shortStrings, textstring!, "body") { Name = "Body" }, "content", "Content");
                if (type.HasIdentity) await types.UpdateAsync(type, Constants.Security.SuperUserKey);
                else await types.CreateAsync(type, Constants.Security.SuperUserKey);
            }

            // Members that are the same in Umbraco 16, 17 and 18: the editing and publishing
            // services to write, the entity service to read.
            // The first root page answers at "/". A root made before the fixture page keeps that page on a URL of its own.
            if (_home == Guid.Empty || entities.Get(_home, UmbracoObjectTypes.Document) is null)
            {
                var home = await editing.CreateAsync(
                    new ContentCreateModel
                    {
                        ContentTypeKey = types.Get(TypeAlias)!.Key,
                        ParentKey = null,
                        Variants = [new VariantModel { Name = "Offline fixture home" }],
                        Properties = [],
                    },
                    Constants.Security.SuperUserKey);
                _home = home.Result.Content!.Key;
                await publishing.PublishAsync(_home, [new CulturePublishScheduleModel { Culture = "*" }], Constants.Security.SuperUserKey);
            }

            // The second page lets a test change which page is chosen.
            var useOther = other == true;
            var chosen = useOther ? _other : _node;
            if (chosen == Guid.Empty || entities.Get(chosen, UmbracoObjectTypes.Document) is null)
            {
                var created = await editing.CreateAsync(
                    new ContentCreateModel
                    {
                        ContentTypeKey = types.Get(TypeAlias)!.Key,
                        ParentKey = null,
                        Variants = [new VariantModel { Name = useOther ? "Offline fixture other" : "Offline fixture" }],
                        Properties = [],
                    },
                    Constants.Security.SuperUserKey);
                chosen = created.Result.Content!.Key;
                if (useOther) _other = chosen;
                else _node = chosen;
            }

            // Publishing a published page again is harmless, and it keeps a retry from needing to read the state.
            await publishing.PublishAsync(chosen, [new CulturePublishScheduleModel { Culture = "*" }], Constants.Security.SuperUserKey);

            var url = "#";
            for (var i = 0; i < 50 && url == "#"; i++)
            {
                using (contexts.EnsureUmbracoContext())
                {
                    url = urls.GetUrl(chosen, UrlMode.Relative, null, Local);
                }

                if (url == "#") await Task.Delay(100);
            }

            Write(keyValues, refreshers, new
            {
                revision = DateTime.UtcNow.Ticks,
                manifest = new { },
                offlinePage = new { documentKey = chosen },
                revisionSecret = "fixture-secret-not-for-production",
            });
            return Results.Json(new { key = chosen, url });
        });

        // Changes what the page says and saves and publishes the node again at the same URL.
        app.MapPost("/test-offline/republish", async (
            string text,
            IContentEditingService editing,
            IContentPublishingService publishing) =>
        {
            PwaOfflineFixtureController.Heading = text;
            var updated = await editing.UpdateAsync(
                _node,
                new ContentUpdateModel
                {
                    Variants = [new VariantModel { Name = "Offline fixture" }],
                    Properties = [new PropertyValueModel { Alias = "body", Value = text }],
                },
                Constants.Security.SuperUserKey);
            if (!updated.Success) return Results.Problem("The page could not be updated.");

            await publishing.PublishAsync(_node, [new CulturePublishScheduleModel { Culture = "*" }], Constants.Security.SuperUserKey);
            return Results.Ok();
        });

        app.MapPost("/test-offline/mode", (string value) =>
        {
            PwaOfflineFixtureController.Mode = value;
            return Results.Ok();
        });

        app.MapGet("/test-offline/login", () => Results.Content(
            "<!doctype html><html><head><title>Login fixture</title></head><body>Sign in</body></html>",
            "text/html; charset=utf-8"));

        app.MapGet("/offline-fixture-broken.css", () => Results.StatusCode(500));

        app.MapPost("/test-offline/clear", (IKeyValueService keyValues, CacheRefresherCollection refreshers) =>
        {
            PwaOfflineFixtureController.Heading = "Offline from content";
            PwaOfflineFixtureController.Mode = "";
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
