using System.Data.Common;
using BaryoDev.Umbraco.Pwa.Persistence;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Services;

internal interface IPwaSyncKeyStore
{
    /// <summary>
    /// Records the key. True when the row was inserted, false when the key already exists.
    /// </summary>
    bool TryClaim(string keyHash, DateTime expiresAt);

    /// <summary>Deletes the row, so a failed attempt can be retried with the same key.</summary>
    void Release(string keyHash);

    /// <summary>Deletes rows whose expiry is before <paramref name="now"/>. Returns how many.</summary>
    int DeleteExpired(DateTime now);
}

internal class PwaSyncKeyStore : IPwaSyncKeyStore
{
    private readonly IScopeProvider _scopeProvider;

    public PwaSyncKeyStore(IScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

    public bool TryClaim(string keyHash, DateTime expiresAt)
    {
        try
        {
            using var scope = _scopeProvider.CreateScope();
            scope.Database.Insert(new PwaSyncKeyDto { KeyHash = keyHash, ExpiresAt = expiresAt });
            scope.Complete();
            return true;
        }
        catch (DbException)
        {
            // The unique constraint is the arbiter. Any other database failure leaves no row,
            // and is not a duplicate, so it is not swallowed.
            if (Exists(keyHash)) return false;
            throw;
        }
    }

    public void Release(string keyHash)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        scope.Database.Execute(
            $"DELETE FROM {PwaSyncKeyDto.TableName} WHERE keyHash = @keyHash",
            new { keyHash });
    }

    public int DeleteExpired(DateTime now)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        return scope.Database.Execute(
            $"DELETE FROM {PwaSyncKeyDto.TableName} WHERE expiresAt < @now",
            new { now });
    }

    private bool Exists(string keyHash)
    {
        using var scope = _scopeProvider.CreateScope(autoComplete: true);
        return scope.Database.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM {PwaSyncKeyDto.TableName} WHERE keyHash = @keyHash",
            new { keyHash }) > 0;
    }
}
