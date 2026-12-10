using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Controllers;
using BaryoDev.Umbraco.Pwa.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Infrastructure.Scoping;
using Umbraco.Extensions;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>What the changes endpoint answered.</summary>
public sealed record ChangesAnswer(string Mark, List<string> Urls, bool Truncated);

/// <summary>
/// A real Umbraco with the content changes endpoint switched on, a template and a content type,
/// and one published home page for test pages to sit under.
/// </summary>
/// <remarks>
/// A second host rather than a switch on the shared one: the endpoint is off by default and the
/// rest of the suite relies on that, and published content at the root changes what the readiness
/// tests see. MaxPages is 3 so the cap is reachable with a few nodes, and the request limit is off
/// so only the test that is about it meets it.
/// </remarks>
public class ContentSyncFixture : UmbracoSiteFixture, IAsyncLifetime
{
    private const string TemplateAlias = "pwaSyncPage";

    public IContentType Page { get; private set; } = default!;

    public ITemplate Template { get; private set; } = default!;

    public IContent Home { get; private set; } = default!;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:ContentSync:Enabled", "true");
        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:ContentSync:MaxPages", "3");
        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:ContentSync:MaxRequestsPerMinute", "0");
        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:SkipPaths:0", "/umbraco/");
        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:SkipPaths:1", "/" + SkippedName + "/");
    }

    /// <summary>A page with this name has a URL under a SkipPaths prefix.</summary>
    public const string SkippedName = "pwa-skipped";

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();

        Resolve<PwaChangesSettle>().Window = TimeSpan.Zero;

        var strings = Resolve<IShortStringHelper>();
        var userKey = Constants.Security.SuperUserKey;

        var template = new Template(strings, "Pwa sync page", TemplateAlias)
        {
            Content = "@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage\n<p>page</p>",
        };
        var created = await Resolve<ITemplateService>().CreateAsync(template, userKey);
        created.Success.ShouldBeTrue();
        Template = created.Result!;

        var page = new ContentType(strings, -1) { Alias = "pwaSyncPage", Name = "Pwa sync page", AllowedAsRoot = true };
        page.AllowedTemplates = [Template];
        page.SetDefaultTemplate(Template);
        (await Resolve<IContentTypeService>().CreateAsync(page, userKey)).Success.ShouldBeTrue();
        Page = page;

        Home = Publish("pwa home" + Guid.NewGuid().ToString("N")[..6], parent: null);
    }

    public new async Task DisposeAsync()
    {
        // The template service writes a view file under the host's content root. Leave none behind.
        var views = Path.Combine(Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "Views");
        var file = Path.Combine(views, TemplateAlias + ".cshtml");
        if (System.IO.File.Exists(file)) System.IO.File.Delete(file);
        if (Directory.Exists(views) && !Directory.EnumerateFileSystemEntries(views).Any()) Directory.Delete(views);

        await base.DisposeAsync();
    }

    /// <summary>The test page's URL: a slug name under the home page.</summary>
    public static string UrlOf(IContent content) => $"/{content.Name}/";

    public static string NewName() => "pwa" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>Creates and publishes a page. Without a parent it goes under the home page.</summary>
    public IContent Publish(string? name = null, IContent? parent = null)
    {
        var content = new Content(
            name ?? NewName(),
            parent?.Id ?? (Home?.Id ?? -1),
            Page,
            (string?)null);

        var contentService = Resolve<IContentService>();
        contentService.Save(content);
        contentService.Publish(content, ["*"]).Success.ShouldBeTrue();

        return contentService.GetById(content.Key)!;
    }

    public async Task<ChangesAnswer> ChangesAsync(string? since = null)
    {
        using var response = await Client.GetAsync(Route(since));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();

        return (await response.Content.ReadFromJsonAsync<ChangesAnswer>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
    }

    public static string Route(string? since) =>
        "/umbraco/pwa/api/changes" + (since is null ? string.Empty : "?since=" + Uri.EscapeDataString(since));

    /// <summary>
    /// Asks until the page is listed. Umbraco updates its URL cache as a publish completes, and a
    /// test that asserts something is absent must first know the URLs were ready.
    /// </summary>
    public async Task<ChangesAnswer> ChangesListingAsync(string since, string url)
    {
        ChangesAnswer answer = null!;

        for (var attempt = 0; attempt < 25; attempt++)
        {
            answer = await ChangesAsync(since);
            if (answer.Urls.Contains(url)) return answer;
            await Task.Delay(200);
        }

        answer.Urls.ShouldContain(url);
        return answer;
    }

    public bool HasRow(Guid nodeKey)
    {
        using var scope = Resolve<IScopeProvider>().CreateScope(autoComplete: true);
        return scope.Database.Fetch<PwaContentChangeDto>(
            scope.SqlContext.Sql()
                .Select<PwaContentChangeDto>()
                .From<PwaContentChangeDto>()
                .Where<PwaContentChangeDto>(x => x.NodeKey == nodeKey)).Count > 0;
    }

    public void ClearRows()
    {
        using var scope = Resolve<IScopeProvider>().CreateScope();
        scope.Database.Execute($"DELETE FROM {PwaContentChangeDto.TableName}");
        scope.Complete();
    }

    public void DeleteRow(Guid nodeKey)
    {
        using var scope = Resolve<IScopeProvider>().CreateScope();
        scope.Database.Execute($"DELETE FROM {PwaContentChangeDto.TableName} WHERE nodeKey = @0", nodeKey);
        scope.Complete();
    }

    public void SetPublishedAt(Guid nodeKey, DateTime utc)
    {
        using var scope = Resolve<IScopeProvider>().CreateScope();
        var row = scope.Database.Fetch<PwaContentChangeDto>(
            scope.SqlContext.Sql()
                .Select<PwaContentChangeDto>()
                .From<PwaContentChangeDto>()
                .Where<PwaContentChangeDto>(x => x.NodeKey == nodeKey)).Single();
        row.PublishedAt = utc;
        scope.Database.Update(row);
        scope.Complete();
    }
}

/// <summary>An endpoint with a limit of two requests a minute and no content behind it.</summary>
public class ContentSyncLimitedFixture : UmbracoSiteFixture
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:ContentSync:Enabled", "true");
        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:ContentSync:MaxRequestsPerMinute", "2");
    }
}

/// <summary>The endpoint is off and the limit is two requests a minute.</summary>
public class ContentSyncDisabledLimitedFixture : UmbracoSiteFixture
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:ContentSync:Enabled", "false");
        builder.UseSetting("BaryoDev:Pwa:ServiceWorker:ContentSync:MaxRequestsPerMinute", "2");
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class ContentSyncDisabledLimitedCollection : ICollectionFixture<ContentSyncDisabledLimitedFixture>
{
    public const string Name = "umbraco-content-sync-disabled-limited";
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class ContentSyncCollection: ICollectionFixture<ContentSyncFixture>
{
    public const string Name = "umbraco-content-sync";
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class ContentSyncLimitedCollection : ICollectionFixture<ContentSyncLimitedFixture>
{
    public const string Name = "umbraco-content-sync-limited";
}
