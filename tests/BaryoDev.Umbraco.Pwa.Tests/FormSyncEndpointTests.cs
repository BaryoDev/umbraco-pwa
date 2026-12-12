using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Tests;

[Collection(FormSyncCollection.Name)]
public class FormSyncEndpointTests
{
    private readonly FormSyncFixture _site;
    private readonly RecordingFormHandler _handler = new();

    public FormSyncEndpointTests(FormSyncFixture site)
    {
        _site = site;
        _site.Handler = _handler;
    }

    private static readonly object Plain = new Dictionary<string, string[]> { ["name"] = ["Ana"], ["tags"] = ["a", "b"] };

    [Fact]
    public async Task A_token_is_issued_with_a_key_and_an_expiry_and_is_not_cached()
    {
        using var response = await _site.Client.GetAsync($"{FormSyncFixture.Route}/token?form=contact");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var json = await FormSyncFixture.ReadAsync(response);
        json.GetProperty("token").GetString().ShouldNotBeNullOrWhiteSpace();
        Regex.IsMatch(json.GetProperty("key").GetString()!, "^[0-9a-f]{32}$").ShouldBeTrue();
        json.GetProperty("expiresAt").GetDateTime().ShouldBeGreaterThan(DateTime.UtcNow.AddHours(71));
    }

    [Fact]
    public async Task Two_tokens_carry_different_keys()
    {
        var first = await _site.TokenAsync();
        var second = await _site.TokenAsync();

        first.Key.ShouldNotBe(second.Key);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("Contact")]
    [InlineData("")]
    public async Task A_token_is_refused_for_a_form_that_is_not_listed(string form)
    {
        using var response = await _site.Client.GetAsync($"{FormSyncFixture.Route}/token?form={form}");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_token_is_refused_when_no_form_is_named()
    {
        using var response = await _site.Client.GetAsync($"{FormSyncFixture.Route}/token");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_submission_is_handed_to_the_handler_once_and_accepted()
    {
        var (token, _) = await _site.TokenAsync();

        using var response = await _site.PostAsync(token, Plain);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FormSyncFixture.ReadAsync(response)).GetProperty("status").GetString().ShouldBe("accepted");
        var call = _handler.Calls.ShouldHaveSingleItem();
        call.FormId.ShouldBe("contact");
        call.Values["name"].ShouldBe(["Ana"]);
        call.Values["tags"].ShouldBe(["a", "b"]);
    }

    [Fact]
    public async Task A_single_string_value_is_read_as_one_value()
    {
        var (token, _) = await _site.TokenAsync();

        using var response = await _site.PostAsync(token, new { name = "Ana" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _handler.Calls.ShouldHaveSingleItem().Values["name"].ShouldBe(["Ana"]);
    }

    [Fact]
    public async Task The_same_token_again_is_a_duplicate_and_the_handler_is_not_called_again()
    {
        var (token, _) = await _site.TokenAsync();
        using var first = await _site.PostAsync(token, Plain);

        using var second = await _site.PostAsync(token, Plain);

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FormSyncFixture.ReadAsync(second)).GetProperty("status").GetString().ShouldBe("duplicate");
        _handler.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_expired_token_answers_400_expired_and_nothing_is_called()
    {
        var tokens = _site.Resolve<PwaFormSyncTokens>();
        tokens.UtcNow = () => DateTimeOffset.UtcNow.AddDays(-30);
        string token;
        try
        {
            (token, _) = await _site.TokenAsync();
        }
        finally
        {
            tokens.UtcNow = () => DateTimeOffset.UtcNow;
        }

        using var response = await _site.PostAsync(token, Plain);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await FormSyncFixture.ReadAsync(response)).GetProperty("status").GetString().ShouldBe("expired");
        _handler.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_tampered_token_answers_400_expired()
    {
        var (token, _) = await _site.TokenAsync();
        var middle = token.Length / 2;
        var tampered = token[..middle] + (token[middle] == 'A' ? 'B' : 'A') + token[(middle + 1)..];

        using var response = await _site.PostAsync(tampered, Plain);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await FormSyncFixture.ReadAsync(response)).GetProperty("status").GetString().ShouldBe("expired");
        _handler.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_token_that_is_not_a_token_answers_400_expired()
    {
        using var response = await _site.PostAsync("not-a-token", Plain);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await FormSyncFixture.ReadAsync(response)).GetProperty("status").GetString().ShouldBe("expired");
    }

    [Theory]
    [InlineData("http://evil.example")]
    [InlineData("null")]
    [InlineData("https://localhost")]
    public async Task A_post_from_another_origin_is_refused(string origin)
    {
        var (token, _) = await _site.TokenAsync();

        using var refused = await _site.PostAsync(token, Plain, origin);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        _handler.Calls.ShouldBeEmpty();

        using var accepted = await _site.PostAsync(token, Plain);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        _handler.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_post_with_neither_origin_nor_fetch_metadata_is_refused()
    {
        var (token, _) = await _site.TokenAsync();

        using var response = await _site.PostAsync(token, Plain, origin: null);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("same-origin", HttpStatusCode.OK)]
    [InlineData("cross-site", HttpStatusCode.Forbidden)]
    [InlineData("same-site", HttpStatusCode.Forbidden)]
    public async Task Fetch_metadata_decides_when_there_is_no_origin_header(string site, HttpStatusCode expected)
    {
        var (token, _) = await _site.TokenAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, FormSyncFixture.Route)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { token, values = Plain }), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Sec-Fetch-Site", site);

        using var response = await _site.Client.SendAsync(request);

        response.StatusCode.ShouldBe(expected);
    }

    [Fact]
    public async Task With_no_handler_the_answer_is_501_and_a_later_request_with_one_still_succeeds()
    {
        var (token, _) = await _site.TokenAsync();
        _site.Handler = null;

        using var missing = await _site.PostAsync(token, Plain);

        missing.StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
        (await FormSyncFixture.ReadAsync(missing)).GetProperty("status").GetString().ShouldBe("no-handler");

        _site.Handler = _handler;
        using var later = await _site.PostAsync(token, Plain);

        later.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FormSyncFixture.ReadAsync(later)).GetProperty("status").GetString().ShouldBe("accepted");
        _handler.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_invalid_result_answers_422_with_errors_and_releases_the_key()
    {
        _handler.Behavior = _ => PwaFormSubmissionResult.Invalid(new Dictionary<string, string[]> { ["email"] = ["Required"] });
        var (token, _) = await _site.TokenAsync();

        using var first = await _site.PostAsync(token, Plain);

        first.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var json = await FormSyncFixture.ReadAsync(first);
        json.GetProperty("status").GetString().ShouldBe("invalid");
        json.GetProperty("errors").GetProperty("email")[0].GetString().ShouldBe("Required");

        _handler.Behavior = _ => PwaFormSubmissionResult.Accepted();
        using var second = await _site.PostAsync(token, Plain);

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FormSyncFixture.ReadAsync(second)).GetProperty("status").GetString().ShouldBe("accepted");
        _handler.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_rejected_result_answers_422_with_the_reason_cut_to_300_characters_and_releases_the_key()
    {
        _handler.Behavior = _ => PwaFormSubmissionResult.Rejected(new string('r', 500));
        var (token, _) = await _site.TokenAsync();

        using var first = await _site.PostAsync(token, Plain);

        first.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var json = await FormSyncFixture.ReadAsync(first);
        json.GetProperty("status").GetString().ShouldBe("rejected");
        json.GetProperty("reason").GetString()!.Length.ShouldBe(300);

        using var second = await _site.PostAsync(token, Plain);
        _handler.Calls.Count.ShouldBe(2);
        second.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task A_handler_that_throws_answers_502_and_releases_the_key()
    {
        _handler.Behavior = _ => throw new InvalidOperationException("boom");
        var (token, _) = await _site.TokenAsync();

        using var first = await _site.PostAsync(token, Plain);

        first.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await FormSyncFixture.ReadAsync(first)).GetProperty("status").GetString().ShouldBe("failed");

        _handler.Behavior = _ => PwaFormSubmissionResult.Accepted();
        using var second = await _site.PostAsync(token, Plain);

        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FormSyncFixture.ReadAsync(second)).GetProperty("status").GetString().ShouldBe("accepted");
        _handler.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_refused_with_415()
    {
        var (token, _) = await _site.TokenAsync();

        using var response = await _site.PostRawAsync("token=" + token, "application/x-www-form-urlencoded");

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
        _handler.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"values\":{}}")]
    [InlineData("{\"token\":\"x\"}")]
    [InlineData("{\"token\":\"x\",\"values\":{\"a\":1}}")]
    [InlineData("{\"token\":\"x\",\"values\":{\"a\":[1]}}")]
    public async Task A_body_of_the_wrong_shape_is_refused_with_400(string body)
    {
        using var response = await _site.PostRawAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        _handler.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(100, 10, 10, 1, true)]
    [InlineData(1, 200, 10, 1, true)]
    [InlineData(1, 10, 20_000, 1, true)]
    [InlineData(1, 10, 10, 50, true)]
    [InlineData(101, 10, 10, 1, false)]
    [InlineData(1, 201, 10, 1, false)]
    [InlineData(1, 10, 20_001, 1, false)]
    [InlineData(1, 10, 10, 51, false)]
    public async Task The_field_limits_hold_at_the_boundary(int fields, int nameLength, int valueLength, int valuesPerField, bool allowed)
    {
        var (token, _) = await _site.TokenAsync();
        var values = new Dictionary<string, string[]>();
        for (var i = 0; i < fields; i++)
        {
            var name = i.ToString().PadLeft(nameLength, 'f');
            values[name] = Enumerable.Repeat(new string('v', valueLength), valuesPerField).ToArray();
        }

        using var response = await _site.PostAsync(token, values);

        response.StatusCode.ShouldBe(allowed ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        _handler.Calls.Count.ShouldBe(allowed ? 1 : 0);

        if (!allowed)
        {
            using var valid = await _site.PostAsync(token, Plain);
            valid.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_body_over_64_kilobytes_is_refused_before_it_is_claimed()
    {
        var (token, _) = await _site.TokenAsync();
        var big = new string('v', 20_000);
        var over = new Dictionary<string, string[]> { ["a"] = [big], ["b"] = [big], ["c"] = [big], ["d"] = [big] };
        var under = new Dictionary<string, string[]> { ["a"] = [big], ["b"] = [big], ["c"] = [big] };

        using var refused = await _site.PostAsync(token, over);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        _handler.Calls.ShouldBeEmpty();

        using var accepted = await _site.PostAsync(token, under);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        _handler.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Nothing_submitted_and_no_key_appears_in_the_logs()
    {
        var (token, key) = await _site.TokenAsync();
        var value = "secret-" + Guid.NewGuid().ToString("N");
        var values = new { note = value };

        _handler.Behavior = p => throw new InvalidOperationException("failed on " + p.Values["note"][0]);
        using var threw = await _site.PostAsync(token, values);
        threw.StatusCode.ShouldBe(HttpStatusCode.BadGateway);

        _handler.Behavior = _ => PwaFormSubmissionResult.Invalid(new Dictionary<string, string[]> { ["note"] = ["bad"] });
        using var invalid = await _site.PostAsync(token, values);
        invalid.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        _handler.Behavior = _ => PwaFormSubmissionResult.Accepted();
        using var accepted = await _site.PostAsync(token, values);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);

        var lines = _site.Logs.Lines.ToArray();
        lines.ShouldContain(l => l.Contains("forms sync handler failed"));
        lines.ShouldNotContain(l => l.Contains(value));
        lines.ShouldNotContain(l => l.Contains(key));
        lines.ShouldNotContain(l => l.Contains(token));
    }

    [Fact]
    public async Task The_token_endpoint_is_not_limited_when_the_limit_is_zero()
    {
        for (var i = 0; i < 40; i++)
        {
            using var response = await _site.Client.GetAsync($"{FormSyncFixture.Route}/token?form=contact");
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }
}

[Collection(FormSyncDisabledCollection.Name)]
public class FormSyncDisabledTests
{
    private readonly FormSyncDisabledFixture _site;

    public FormSyncDisabledTests(FormSyncDisabledFixture site) => _site = site;

    [Fact]
    public async Task Both_endpoints_answer_404_when_forms_sync_is_off_and_never_cost_a_permit()
    {
        for (var i = 0; i < 5; i++)
        {
            using var token = await _site.Client.GetAsync($"{FormSyncFixture.Route}/token?form=contact");
            using var post = await _site.PostAsync("x", new { a = "b" });

            token.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            post.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }
}

[Collection(FormSyncLimitedCollection.Name)]
public class FormSyncRateLimitTests
{
    private readonly FormSyncLimitedFixture _site;

    public FormSyncRateLimitTests(FormSyncLimitedFixture site) => _site = site;

    [Fact]
    public async Task A_caller_past_the_limit_gets_429_on_either_endpoint_from_one_shared_budget()
    {
        using var first = await _site.Client.GetAsync($"{FormSyncFixture.Route}/token?form=contact");
        using var second = await _site.PostAsync("x", new { a = "b" });
        using var third = await _site.Client.GetAsync($"{FormSyncFixture.Route}/token?form=contact");

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        third.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        third.Headers.RetryAfter.ShouldNotBeNull();
        third.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeGreaterThan(0);
    }
}
