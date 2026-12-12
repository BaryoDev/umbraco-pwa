using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Infrastructure.BackgroundJobs;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// Deletes expired idempotency keys. It runs whether or not FormSync is on, so turning the feature
/// off still cleans up the rows it left.
/// </summary>
internal class PwaSyncKeyRetentionJob : IRecurringBackgroundJob
{
    private readonly IPwaSyncKeyStore _store;

    public PwaSyncKeyRetentionJob(IPwaSyncKeyStore store) => _store = store;

    private Task RunRetentionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _store.DeleteExpired(DateTime.UtcNow);
        return Task.CompletedTask;
    }

    internal Task RunForTestsAsync() => RunRetentionAsync(CancellationToken.None);

    public TimeSpan Period { get; } = TimeSpan.FromDays(1);

    public TimeSpan Delay { get; } = TimeSpan.FromMinutes(1);

    public TimeSpan IgnoredDelay { get; } = TimeSpan.FromMinutes(1);

    // Single and SchedulingPublisher, as for the install retention job: running on every role
    // would have each subscriber in a load-balanced fleet issue the same daily DELETE.
    public ServerRole[] ServerRoles { get; } = [ServerRole.Single, ServerRole.SchedulingPublisher];

    public event EventHandler? PeriodChanged;

    public event EventHandler? IgnoredDelayChanged;

    public Task RunJobAsync() => RunRetentionAsync(CancellationToken.None);

    public Task RunJobAsync(CancellationToken cancellationToken) =>
        RunRetentionAsync(cancellationToken);
}
