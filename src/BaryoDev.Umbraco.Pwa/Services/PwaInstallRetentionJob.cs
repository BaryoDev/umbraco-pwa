using Microsoft.Extensions.Options;
using Umbraco.Cms.Infrastructure.BackgroundJobs;
using Umbraco.Cms.Infrastructure.Scoping;
using Umbraco.Cms.Core.Sync;

namespace BaryoDev.Umbraco.Pwa.Services;

internal class PwaInstallRetentionJob : IRecurringBackgroundJob
{
    internal const int ContentChangeRetentionDays = 30;

    private readonly IScopeProvider _scopeProvider;
    private readonly IOptionsMonitor<PwaOptions> _options;

    public PwaInstallRetentionJob(IScopeProvider scopeProvider, IOptionsMonitor<PwaOptions> options)
    {
        _scopeProvider = scopeProvider;
        _options = options;
    }

    private Task RunRetentionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Independent of RetentionDays: a publish record older than the endpoint's look-back
        // window can never be listed.
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        scope.Database.Execute(
            $"DELETE FROM {Persistence.PwaContentChangeDto.TableName} WHERE publishedAt < @cutoff",
            new { cutoff = DateTime.UtcNow.AddDays(-ContentChangeRetentionDays) });

        var retentionDays = _options.CurrentValue.RetentionDays;
        if (retentionDays <= 0) return Task.CompletedTask;

        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        scope.Database.Execute(
            $"DELETE FROM {Persistence.PwaInstallDto.TableName} WHERE lastSeenAt < @cutoff",
            new {cutoff});

        return Task.CompletedTask;
    }

    internal Task RunForTestsAsync() => RunRetentionAsync(CancellationToken.None);

    public TimeSpan Period { get; } = TimeSpan.FromDays(1);

    public TimeSpan Delay { get; } = TimeSpan.FromMinutes(1);

    public TimeSpan IgnoredDelay { get; } = TimeSpan.FromMinutes(1);

    // Single and SchedulingPublisher, matching Umbraco's own default for recurring
    // jobs. Running on every role would have each subscriber in a load-balanced
    // fleet issue the same daily DELETE.
    public ServerRole[] ServerRoles { get; } = [ServerRole.Single, ServerRole.SchedulingPublisher];

    public event EventHandler? PeriodChanged;

    public event EventHandler? IgnoredDelayChanged;

    public Task RunJobAsync() => RunRetentionAsync(CancellationToken.None);

    public Task RunJobAsync(CancellationToken cancellationToken) =>
        RunRetentionAsync(cancellationToken);
}
