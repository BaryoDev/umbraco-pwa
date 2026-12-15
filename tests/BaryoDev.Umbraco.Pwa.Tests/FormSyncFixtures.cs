using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Models;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>A handler that records what it was given and answers as it is told to.</summary>
public sealed class RecordingFormHandler : IPwaFormSubmissionHandler
{
    private readonly ConcurrentQueue<PwaFormSubmission> _calls = new();

    public IReadOnlyCollection<PwaFormSubmission> Calls => _calls;

    public Func<PwaFormSubmission, PwaFormSubmissionResult> Behavior { get; set; } =
        _ => PwaFormSubmissionResult.Accepted();

    /// <summary>When set, used instead of <see cref="Behavior"/>, so a test can ignore the token.</summary>
    public Func<PwaFormSubmission, CancellationToken, Task<PwaFormSubmissionResult>>? AsyncBehavior { get; set; }

    public Task<PwaFormSubmissionResult> SubmitAsync(PwaFormSubmission submission, CancellationToken cancellationToken)
    {
        _calls.Enqueue(submission);
        return AsyncBehavior is { } run
            ? run(submission, cancellationToken)
            : Task.FromResult(Behavior(submission));
    }
}

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Capture(categoryName, Lines);

    public void Dispose()
    {
    }

    private sealed class Capture(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{category} {formatter(state, exception)} {exception}");
    }
}

public sealed class CapturedLogger<T>(CapturingLoggerProvider provider) : ILogger<T>
{
    private readonly ILogger _inner = provider.CreateLogger(typeof(T).FullName!);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        _inner.Log(logLevel, eventId, state, exception, formatter);
}

internal sealed class SwitchableKeyStore(IPwaSyncKeyStore inner, FormSyncFixture site) : IPwaSyncKeyStore
{
    public bool TryClaim(string keyHash, DateTime expiresAt) => inner.TryClaim(keyHash, expiresAt);

    public void Release(string keyHash)
    {
        if (site.FailRelease) throw new InvalidOperationException("release failed");
        inner.Release(keyHash);
    }

    public int DeleteExpired(DateTime now) => inner.DeleteExpired(now);
}

/// <summary>
/// A real Umbraco with forms sync on for the form "contact", the request limit off, a log capture,
/// and a handler slot the tests fill or leave empty.
/// </summary>
public class FormSyncFixture : UmbracoSiteFixture
{
    public const string FormId = "contact";

    public const string Route = "/umbraco/pwa/api/forms-sync";

    public CapturingLoggerProvider Logs { get; } = new();

    /// <summary>The registered handler. Null means the site registered none.</summary>
    public RecordingFormHandler? Handler { get; set; } = new();

    /// <summary>When true, releasing a key throws, as a lost database connection would.</summary>
    public bool FailRelease { get; set; }

    protected virtual bool Enabled => true;

    protected virtual int MaxRequestsPerMinute => 0;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseSetting("BaryoDev:Pwa:FormSync:Enabled", Enabled ? "true" : "false");
        builder.UseSetting("BaryoDev:Pwa:FormSync:FormIds:0", FormId);
        builder.UseSetting("BaryoDev:Pwa:FormSync:MaxRequestsPerMinute", MaxRequestsPerMinute.ToString());

        builder.ConfigureServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(Logs);
            // Umbraco's Serilog factory ignores added providers, so the controller's logger is replaced.
            services.AddSingleton<ILogger<BaryoDev.Umbraco.Pwa.Controllers.PwaFormSyncController>>(
                new CapturedLogger<BaryoDev.Umbraco.Pwa.Controllers.PwaFormSyncController>(Logs));
            services.AddTransient<IPwaFormSubmissionHandler>(_ => Handler!);
            services.AddSingleton<IPwaSyncKeyStore>(sp =>
                new SwitchableKeyStore(ActivatorUtilities.CreateInstance<PwaSyncKeyStore>(sp), this));
        });
    }

    public async Task<(string Token, string Key)> TokenAsync(string form = FormId)
    {
        using var response = await Client.GetAsync($"{Route}/token?form={Uri.EscapeDataString(form)}");
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (json.GetProperty("token").GetString()!, json.GetProperty("key").GetString()!);
    }

    public Task<HttpResponseMessage> PostRawAsync(string body, string contentType = "application/json", string? origin = "http://localhost")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        };
        if (origin is not null) request.Headers.Add("Origin", origin);
        return Client.SendAsync(request);
    }

    public Task<HttpResponseMessage> PostAsync(string token, object values, string? origin = "http://localhost") =>
        PostRawAsync(JsonSerializer.Serialize(new { token, values }), origin: origin);

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();
}

/// <summary>Forms sync is off.</summary>
public class FormSyncDisabledFixture : FormSyncFixture
{
    protected override bool Enabled => false;

    protected override int MaxRequestsPerMinute => 2;
}

/// <summary>Forms sync is on with two requests a minute.</summary>
public class FormSyncLimitedFixture : FormSyncFixture
{
    protected override int MaxRequestsPerMinute => 2;
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class FormSyncCollection : ICollectionFixture<FormSyncFixture>
{
    public const string Name = "umbraco-form-sync";
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class FormSyncDisabledCollection : ICollectionFixture<FormSyncDisabledFixture>
{
    public const string Name = "umbraco-form-sync-disabled";
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class FormSyncLimitedCollection : ICollectionFixture<FormSyncLimitedFixture>
{
    public const string Name = "umbraco-form-sync-limited";
}
