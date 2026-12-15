using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// Issues and reads the stateless token that seals a form id and a server generated key.
/// </summary>
internal sealed class PwaFormSyncTokens
{
    private const string Purpose = "BaryoDev.Umbraco.Pwa.FormSync.Token.v1";

    private readonly ITimeLimitedDataProtector _protector;

    public PwaFormSyncTokens(IDataProtectionProvider provider) =>
        _protector = provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    /// <summary>The clock for the expiry stamped into a new token. Replaced by tests.</summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    public (string Token, string Key, DateTimeOffset ExpiresAt) Issue(string formId, TimeSpan lifetime)
    {
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var expiresAt = UtcNow() + lifetime;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(formId, key));
        return (Convert.ToBase64String(_protector.Protect(payload, expiresAt)), key, expiresAt);
    }

    /// <summary>False for a token that is tampered, expired or from another key ring.</summary>
    public bool TryRead(string token, out string formId, out string key, out DateTimeOffset expiresAt)
    {
        formId = key = string.Empty;
        expiresAt = default;

        try
        {
            var bytes = _protector.Unprotect(Convert.FromBase64String(token), out expiresAt);
            var payload = JsonSerializer.Deserialize<Payload>(bytes);
            if (payload is null || string.IsNullOrEmpty(payload.F) || string.IsNullOrEmpty(payload.K)) return false;
            formId = payload.F;
            key = payload.K;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return false;
        }
    }

    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private sealed record Payload(string F, string K);
}
