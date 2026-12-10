using System.Globalization;
using System.Net;
using BaryoDev.Umbraco.Pwa.Persistence;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The content changes endpoint against a real Umbraco with real nodes. Every guard test also
/// asserts that a public page published alongside is listed, so none of them can pass by the
/// endpoint returning nothing.
/// </summary>
[Collection(ContentSyncCollection.Name)]
public class ContentChangesEndpointTests
{
    private readonly ContentSyncFixture _site;

    public ContentChangesEndpointTests(ContentSyncFixture site) => _site = site;

    private static Task Tick() => Task.Delay(60);

    private async Task Unpublish(IContent content)
    {
        var result = await _site.Resolve<IContentPublishingService>()
            .UnpublishAsync(content.Key, null, Constants.Security.SuperUserKey);
        result.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task A_first_request_with_no_mark_returns_no_urls_and_a_mark_of_now()
    {
        var existing = _site.Publish();

        var first = await _site.ChangesAsync();

        first.Urls.ShouldBeEmpty();
        first.Truncated.ShouldBeFalse();
        var mark = DateTime.Parse(first.Mark, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        mark.Kind.ShouldBe(DateTimeKind.Utc);
        (DateTime.UtcNow - mark).ShouldBeLessThan(TimeSpan.FromMinutes(1));

        await Tick();
        var published = _site.Publish();
        var after = await _site.ChangesListingAsync(first.Mark, ContentSyncFixture.UrlOf(published));
        after.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(existing));
    }

    [Fact]
    public async Task A_page_published_after_the_mark_is_listed_and_one_published_before_is_not()
    {
        var before = _site.Publish();
        var mark = (await _site.ChangesAsync()).Mark;

        await Tick();
        var after = _site.Publish();

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(after));
        answer.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(before));
        answer.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task A_second_publish_after_the_next_mark_is_listed_and_the_first_is_not()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var first = _site.Publish();
        var firstAnswer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(first));

        await Tick();
        var second = _site.Publish();
        var secondAnswer = await _site.ChangesListingAsync(firstAnswer.Mark, ContentSyncFixture.UrlOf(second));

        secondAnswer.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(first));
    }

    [Fact]
    public async Task The_newest_publish_is_listed_first()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var older = _site.Publish();
        await Tick();
        var newer = _site.Publish();

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(newer));

        answer.Urls.ShouldBe([ContentSyncFixture.UrlOf(newer), ContentSyncFixture.UrlOf(older)]);
    }

    [Fact]
    public async Task An_unpublished_page_is_removed()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var keep = _site.Publish();
        var gone = _site.Publish();
        var listed = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(keep));
        listed.Urls.ShouldContain(ContentSyncFixture.UrlOf(gone));

        await Unpublish(gone);

        var answer = await _site.ChangesAsync(mark);
        answer.Urls.ShouldContain(ContentSyncFixture.UrlOf(keep));
        answer.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(gone));
        _site.HasRow(gone.Key).ShouldBeFalse();
        _site.HasRow(keep.Key).ShouldBeTrue();
    }

    [Fact]
    public async Task A_trashed_page_is_removed()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var keep = _site.Publish();
        var gone = _site.Publish();
        var listed = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(keep));
        listed.Urls.ShouldContain(ContentSyncFixture.UrlOf(gone));

        _site.Resolve<IContentService>().MoveToRecycleBin(gone);

        var answer = await _site.ChangesAsync(mark);
        answer.Urls.ShouldContain(ContentSyncFixture.UrlOf(keep));
        answer.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(gone));
        _site.HasRow(gone.Key).ShouldBeFalse();
    }

    [Fact]
    public async Task A_deleted_page_is_removed()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var keep = _site.Publish();
        var gone = _site.Publish();
        var listed = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(keep));
        listed.Urls.ShouldContain(ContentSyncFixture.UrlOf(gone));

        _site.Resolve<IContentService>().Delete(gone);

        var answer = await _site.ChangesAsync(mark);
        answer.Urls.ShouldContain(ContentSyncFixture.UrlOf(keep));
        answer.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(gone));
        _site.HasRow(gone.Key).ShouldBeFalse();
    }

    [Fact]
    public async Task A_member_protected_page_is_never_listed_but_its_public_sibling_is()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var open = _site.Publish();
        var secret = _site.Publish();
        var secretChild = _site.Publish(parent: secret);

        var entry = new PublicAccessEntry(
            secret,
            open,
            open,
            [new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "pwa-members" }]);
        _site.Resolve<IPublicAccessService>().Save(entry).Success.ShouldBeTrue();

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(open));

        // Both were recorded, so the guard and not the recording is what leaves them out.
        _site.HasRow(secret.Key).ShouldBeTrue();
        _site.HasRow(secretChild.Key).ShouldBeTrue();
        answer.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(secret));
        answer.Urls.ShouldNotContain(u => u.Contains(secret.Name!));
    }

    [Fact]
    public async Task A_page_moved_under_a_protected_parent_after_its_publish_is_no_longer_listed_but_a_public_page_is()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var open = _site.Publish();
        var secret = _site.Publish();
        var moved = _site.Publish();
        var movedChild = _site.Publish(parent: moved);

        var entry = new PublicAccessEntry(
            secret,
            open,
            open,
            [new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "pwa-members" }]);
        _site.Resolve<IPublicAccessService>().Save(entry).Success.ShouldBeTrue();

        var before = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(moved));
        before.Urls.ShouldContain(ContentSyncFixture.UrlOf(open));

        _site.Resolve<IContentService>().Move(moved, secret.Id).Success.ShouldBeTrue();

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(open));

        _site.HasRow(moved.Key).ShouldBeTrue();
        _site.HasRow(movedChild.Key).ShouldBeTrue();
        answer.Urls.ShouldNotContain(u => u.Contains(moved.Name!));
        answer.Urls.ShouldNotContain(u => u.Contains(movedChild.Name!));
    }

    [Fact]
    public async Task A_page_with_no_url_is_left_out_and_a_public_page_is_listed()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var open = _site.Publish();
        var parent = _site.Publish();
        var orphan = _site.Publish(parent: parent);
        await Unpublish(parent);

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(open));

        _site.HasRow(orphan.Key).ShouldBeTrue();
        answer.Urls.ShouldNotContain(u => u.Contains(orphan.Name!));
    }

    [Fact]
    public async Task A_page_moved_while_nothing_tracked_the_move_is_not_listed_under_a_protected_parent()
    {
        // Moves are never tracked, so this is the state left by a move made while the option was
        // off: the row is untouched and only the live path can tell.
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var open = _site.Publish();
        var secret = _site.Publish();
        var moved = _site.Publish();

        var entry = new PublicAccessEntry(
            secret,
            open,
            open,
            [new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "pwa-members" }]);
        _site.Resolve<IPublicAccessService>().Save(entry).Success.ShouldBeTrue();
        await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(moved));

        _site.Resolve<IContentService>().Move(moved, secret.Id).Success.ShouldBeTrue();

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(open));

        _site.HasRow(moved.Key).ShouldBeTrue();
        answer.Urls.ShouldNotContain(u => u.Contains(moved.Name!));
    }

    [Fact]
    public async Task Rows_that_no_longer_resolve_to_a_page_are_skipped_and_say_there_may_be_more()
    {
        _site.ClearRows();
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var real = _site.Publish();
        await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(real));

        // MaxPages is 3, so 9 rows are read and all of them are newer than the real page.
        for (var i = 0; i < 9; i++) InsertRow(Guid.NewGuid(), DateTime.UtcNow.AddSeconds(1 + i));

        var answer = await _site.ChangesAsync(mark);

        answer.Urls.ShouldBeEmpty();
        answer.Truncated.ShouldBeTrue();
        _site.ClearRows();
    }

    [Fact]
    public async Task More_pages_than_the_cap_lists_the_newest_and_says_it_was_truncated()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();

        var pages = new List<IContent>();
        for (var i = 0; i < 5; i++)
        {
            pages.Add(_site.Publish());
            await Tick();
        }

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(pages[4]));

        answer.Truncated.ShouldBeTrue();
        answer.Urls.ShouldBe(
            [ContentSyncFixture.UrlOf(pages[4]), ContentSyncFixture.UrlOf(pages[3]), ContentSyncFixture.UrlOf(pages[2])]);
    }

    [Fact]
    public async Task Pages_within_the_cap_are_not_truncated()
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var a = _site.Publish();
        await Tick();
        var b = _site.Publish();

        var answer = await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(b));

        answer.Truncated.ShouldBeFalse();
        answer.Urls.ShouldContain(ContentSyncFixture.UrlOf(a));
    }

    [Fact]
    public async Task A_mark_older_than_thirty_days_counts_as_thirty_days()
    {
        _site.ClearRows();
        var old = _site.Publish();
        var recent = _site.Publish();
        var listed = await _site.ChangesListingAsync(DateTime.UtcNow.AddMinutes(-5).ToString("O"), ContentSyncFixture.UrlOf(recent));
        listed.Urls.ShouldContain(ContentSyncFixture.UrlOf(old));

        _site.SetPublishedAt(old.Key, DateTime.UtcNow.AddDays(-40));
        _site.SetPublishedAt(recent.Key, DateTime.UtcNow.AddDays(-10));

        var answer = await _site.ChangesAsync(DateTime.UtcNow.AddDays(-60).ToString("O"));

        answer.Urls.ShouldContain(ContentSyncFixture.UrlOf(recent));
        answer.Urls.ShouldNotContain(ContentSyncFixture.UrlOf(old));
    }

    [Theory]
    [InlineData("not a date")]
    [InlineData("")]
    [InlineData("9999-01-01T00:00:00Z")]
    public async Task A_future_or_garbage_mark_is_treated_as_no_mark(string since)
    {
        var mark = (await _site.ChangesAsync()).Mark;
        await Tick();
        var page = _site.Publish();
        await _site.ChangesListingAsync(mark, ContentSyncFixture.UrlOf(page));

        var answer = await _site.ChangesAsync(since);

        answer.Urls.ShouldBeEmpty();
        DateTime.Parse(answer.Mark, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            .ShouldBeLessThanOrEqualTo(DateTime.UtcNow);
    }

    [Fact]
    public void The_handler_does_nothing_while_the_option_is_off()
    {
        var page = _site.Publish();
        _site.HasRow(page.Key).ShouldBeTrue();
        _site.DeleteRow(page.Key);

        var notification = new ContentPublishedNotification(page, new EventMessages());

        Handler(enabled: false).Handle(notification);
        _site.HasRow(page.Key).ShouldBeFalse();

        Handler(enabled: true).Handle(notification);
        _site.HasRow(page.Key).ShouldBeTrue();
    }

    [Fact]
    public async Task The_retention_job_deletes_rows_older_than_thirty_days_and_keeps_newer_ones()
    {
        var old = Guid.NewGuid();
        var recent = Guid.NewGuid();
        InsertRow(old, DateTime.UtcNow.AddDays(-31));
        InsertRow(recent, DateTime.UtcNow.AddDays(-29));

        await new PwaInstallRetentionJob(_site.Resolve<IScopeProvider>(), new FixedOptions(new PwaOptions()))
            .RunForTestsAsync();

        _site.HasRow(old).ShouldBeFalse();
        _site.HasRow(recent).ShouldBeTrue();
    }

    [Fact]
    public void The_table_holds_a_node_key_and_a_time_and_nothing_else()
    {
        using var scope = _site.Resolve<IScopeProvider>().CreateScope(autoComplete: true);

        var columns = scope.Database
            .Fetch<dynamic>("SELECT name FROM pragma_table_info(@0) ORDER BY cid", PwaContentChangeDto.TableName)
            .Select(r => (string)r.name)
            .ToList();

        columns.ShouldBe(["id", "nodeKey", "publishedAt"]);
    }

    private PwaContentChangeHandler Handler(bool enabled) =>
        new(
            _site.Resolve<IScopeProvider>(),
            new FixedOptions(new PwaOptions { ServiceWorker = new() { ContentSync = new() { Enabled = enabled } } }),
            NullLogger<PwaContentChangeHandler>.Instance);

    private void InsertRow(Guid key, DateTime publishedAt)
    {
        using var scope = _site.Resolve<IScopeProvider>().CreateScope();
        scope.Database.Insert(new PwaContentChangeDto { NodeKey = key, PublishedAt = publishedAt });
        scope.Complete();
    }

    private sealed class FixedOptions(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;
        public PwaOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }
}

/// <summary>The endpoint is off unless a site turns it on.</summary>
[Collection(UmbracoCollection.Name)]
public class ContentChangesOffByDefaultTests
{
    private readonly UmbracoSiteFixture _site;

    public ContentChangesOffByDefaultTests(UmbracoSiteFixture site) => _site = site;

    [Fact]
    public async Task The_endpoint_answers_404_while_content_sync_is_off()
    {
        using var response = await _site.Client.GetAsync(ContentSyncFixture.Route(null));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public void Content_sync_defaults_are_off_24_hours_20_pages_and_30_requests_a_minute()
    {
        var defaults = new PwaOptions().ServiceWorker.ContentSync;

        defaults.Enabled.ShouldBeFalse();
        defaults.MinIntervalHours.ShouldBe(24);
        defaults.MaxPages.ShouldBe(20);
        defaults.MaxRequestsPerMinute.ShouldBe(30);
    }
}

/// <summary>The limit on how often one caller can ask.</summary>
[Collection(ContentSyncLimitedCollection.Name)]
public class ContentChangesRateLimitTests
{
    private readonly ContentSyncLimitedFixture _site;

    public ContentChangesRateLimitTests(ContentSyncLimitedFixture site) => _site = site;

    [Fact]
    public async Task A_caller_past_the_limit_gets_429_with_retry_after()
    {
        using var first = await _site.Client.GetAsync(ContentSyncFixture.Route(null));
        using var second = await _site.Client.GetAsync(ContentSyncFixture.Route(null));
        using var third = await _site.Client.GetAsync(ContentSyncFixture.Route(null));

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        third.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        third.Headers.RetryAfter.ShouldNotBeNull();
        third.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeGreaterThan(0);
    }
}
