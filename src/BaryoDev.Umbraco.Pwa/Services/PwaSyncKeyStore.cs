using System.Data.Common;
using System.Text.RegularExpressions;
using BaryoDev.Umbraco.Pwa.Persistence;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Services;

internal interface IPwaSyncKeyStore
{
    /// <summary>
    /// Records the key. True when the row was inserted, false when the key already exists. The
    /// work never joins the caller's scope or transaction, so a claim stands even if the caller's
    /// scope later rolls back, and a duplicate cannot poison it. The hash must be 64 lowercase hex
    /// characters, otherwise <see cref="ArgumentException"/>.
    /// </summary>
    bool TryClaim(string keyHash, DateTime expiresAt);

    /// <summary>
    /// Deletes the row, so a failed attempt can be retried with the same key. Never joins the
    /// caller's scope. The hash must be 64 lowercase hex characters.
    /// </summary>
    void Release(string keyHash);

    /// <summary>Deletes rows whose expiry is before <paramref name="now"/>. Returns how many.</summary>
    int DeleteExpired(DateTime now);
}

internal partial class PwaSyncKeyStore : IPwaSyncKeyStore
{
    private readonly IScopeProvider _scopeProvider;

    public PwaSyncKeyStore(IScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex HashPattern();

    public bool TryClaim(string keyHash, DateTime expiresAt)
    {
        Validate(keyHash);
        return Detached(() =>
        {
            if (ExistsFastPath(keyHash)) return false;

            try
            {
                Insert(keyHash, expiresAt);
                return true;
            }
            catch (DbException)
            {
                // The unique constraint is the arbiter for a race. A failure that left no row is
                // not a duplicate, so it is not swallowed.
                if (Exists(keyHash)) return false;
                throw;
            }
        });
    }

    public void Release(string keyHash)
    {
        Validate(keyHash);
        Detached(() =>
        {
            using var scope = _scopeProvider.CreateScope(autoComplete: true);
            return scope.Database.Execute(
                $"DELETE FROM {PwaSyncKeyDto.TableName} WHERE keyHash = @keyHash",
                new { keyHash });
        });
    }

    public int DeleteExpired(DateTime now) => Detached(() =>
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        return scope.Database.Execute(
            $"DELETE FROM {PwaSyncKeyDto.TableName} WHERE expiresAt < @now",
            new { now });
    });

    internal virtual bool ExistsFastPath(string keyHash) => Exists(keyHash);

    internal virtual void Insert(string keyHash, DateTime expiresAt)
    {
        using var scope = _scopeProvider.CreateScope();
        scope.Database.Insert(new PwaSyncKeyDto { KeyHash = keyHash, ExpiresAt = expiresAt });
        scope.Complete();
    }

    private bool Exists(string keyHash)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        return scope.Database.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM {PwaSyncKeyDto.TableName} WHERE keyHash = @keyHash",
            new { keyHash }) > 0;
    }

    private static void Validate(string keyHash)
    {
        if (keyHash is null || !HashPattern().IsMatch(keyHash))
        {
            throw new ArgumentException("The key hash must be 64 lowercase hex characters.", nameof(keyHash));
        }
    }

    // Runs on a thread that does not see the caller's ambient scope.
    private static T Detached<T>(Func<T> work)
    {
        AsyncFlowControl? suppressed = ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.SuppressFlow();
        Task<T> task;
        try
        {
            task = Task.Run(work);
        }
        finally
        {
            suppressed?.Undo();
        }

        return task.GetAwaiter().GetResult();
    }
}
