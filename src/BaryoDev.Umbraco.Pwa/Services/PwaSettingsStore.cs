using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// Manifest fields stored in the database. A null field means "use appsettings".
/// </summary>
internal sealed class PwaStoredManifest
{
    public string? Name { get; set; }
    public string? ShortName { get; set; }
    public string? Description { get; set; }
    public string? ThemeColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? Display { get; set; }
    public string? StartUrl { get; set; }
}

internal sealed class PwaStoredSettings
{
    public long Revision { get; set; }
    public PwaStoredManifest Manifest { get; set; } = new();
}

internal readonly record struct PwaSaveResult(bool Conflict, long Revision);

internal interface IPwaSettingsStore
{
    /// <summary>The stored document, or an empty one. Never throws.</summary>
    PwaStoredSettings Read();

    /// <summary>
    /// Saves only when the stored revision is still <paramref name="expectedRevision"/>. Zero
    /// means nothing is stored yet.
    /// </summary>
    PwaSaveResult TrySave(PwaStoredSettings document, long expectedRevision);

    /// <summary>Clears every stored field. The revision still moves forward.</summary>
    void Reset();
}

internal sealed class PwaSettingsStore : IPwaSettingsStore
{
    internal const string Key = "BaryoDevPwa:Settings";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IKeyValueService _keyValues;
    private readonly ICoreScopeProvider _scopeProvider;
    private readonly IRuntimeState _runtimeState;
    private readonly DistributedCache _distributedCache;
    private readonly PwaOptionsChangeTokenSource _changeToken;
    private readonly ILogger<PwaSettingsStore> _logger;

    public PwaSettingsStore(
        IKeyValueService keyValues,
        ICoreScopeProvider scopeProvider,
        IRuntimeState runtimeState,
        DistributedCache distributedCache,
        PwaOptionsChangeTokenSource changeToken,
        ILogger<PwaSettingsStore> logger)
    {
        _keyValues = keyValues;
        _scopeProvider = scopeProvider;
        _runtimeState = runtimeState;
        _distributedCache = distributedCache;
        _changeToken = changeToken;
        _logger = logger;
    }

    public PwaStoredSettings Read()
    {
        if (_runtimeState.Level < RuntimeLevel.Run) return new PwaStoredSettings();

        try
        {
            return Parse(_keyValues.GetValue(Key));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PWA stored settings could not be read.");
            return new PwaStoredSettings();
        }
    }

    public PwaSaveResult TrySave(PwaStoredSettings document, long expectedRevision)
    {
        PwaSaveResult result;
        using (var scope = _scopeProvider.CreateCoreScope(autoComplete: true))
        {
            var raw = _keyValues.GetValue(Key);
            var current = Parse(raw);
            if (current.Revision != expectedRevision) return new PwaSaveResult(true, current.Revision);

            var next = new PwaStoredSettings
            {
                Revision = current.Revision + 1,
                Manifest = document.Manifest ?? new PwaStoredManifest(),
            };
            var json = JsonSerializer.Serialize(next, Json);

            if (raw is null)
            {
                _keyValues.SetValue(Key, json);
            }
            else if (!_keyValues.TrySetValue(Key, raw, json))
            {
                return new PwaSaveResult(true, current.Revision);
            }

            result = new PwaSaveResult(false, next.Revision);
        }

        Announce();
        return result;
    }

    public void Reset()
    {
        using (var scope = _scopeProvider.CreateCoreScope(autoComplete: true))
        {
            var next = new PwaStoredSettings { Revision = Parse(_keyValues.GetValue(Key)).Revision + 1 };
            _keyValues.SetValue(Key, JsonSerializer.Serialize(next, Json));
        }

        Announce();
    }

    private PwaStoredSettings Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new PwaStoredSettings();

        try
        {
            var document = JsonSerializer.Deserialize<PwaStoredSettings>(raw, Json);
            if (document is null) return new PwaStoredSettings();
            document.Manifest ??= new PwaStoredManifest();
            return document;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "PWA stored settings are not valid JSON and were ignored.");
            return new PwaStoredSettings();
        }
    }

    // Local first so this server is correct even if the messenger delivers late or not at all,
    // then the distributed cache tells every other server.
    private void Announce()
    {
        _changeToken.Fire();
        try
        {
            _distributedCache.RefreshAll(PwaSettingsCacheRefresher.UniqueId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PWA settings were saved but other servers could not be told.");
        }
    }
}

/// <summary>
/// Layers stored manifest fields over what appsettings bound. Only non-blank fields apply.
/// </summary>
internal sealed class PwaSettingsOverlay : IPostConfigureOptions<PwaOptions>
{
    private readonly IPwaSettingsStore _store;

    public PwaSettingsOverlay(IPwaSettingsStore store) => _store = store;

    public void PostConfigure(string? name, PwaOptions options) =>
        Apply(options.Manifest, _store.Read().Manifest);

    internal static void Apply(PwaManifestOptions target, PwaStoredManifest stored)
    {
        if (!string.IsNullOrWhiteSpace(stored.Name)) target.Name = stored.Name;
        if (!string.IsNullOrWhiteSpace(stored.ShortName)) target.ShortName = stored.ShortName;
        if (!string.IsNullOrWhiteSpace(stored.Description)) target.Description = stored.Description;
        if (!string.IsNullOrWhiteSpace(stored.ThemeColor)) target.ThemeColor = stored.ThemeColor;
        if (!string.IsNullOrWhiteSpace(stored.BackgroundColor)) target.BackgroundColor = stored.BackgroundColor;
        if (!string.IsNullOrWhiteSpace(stored.Display)) target.Display = stored.Display;
        if (!string.IsNullOrWhiteSpace(stored.StartUrl)) target.StartUrl = stored.StartUrl;
    }
}

/// <summary>Makes <c>IOptionsMonitor&lt;PwaOptions&gt;</c> rebuild when fired.</summary>
internal sealed class PwaOptionsChangeTokenSource : IOptionsChangeTokenSource<PwaOptions>
{
    private CancellationTokenSource _source = new();

    public string? Name => Options.DefaultName;

    public IChangeToken GetChangeToken() => new CancellationChangeToken(Volatile.Read(ref _source).Token);

    public void Fire() => Interlocked.Exchange(ref _source, new CancellationTokenSource()).Cancel();
}

internal sealed class PwaSettingsCacheRefresherNotification(object messageObject, MessageType messageType)
    : CacheRefresherNotification(messageObject, messageType);

/// <summary>
/// Carries "the stored settings changed" to every server in a load-balanced site. Umbraco runs
/// <see cref="RefreshAll"/> on each one.
/// </summary>
internal sealed class PwaSettingsCacheRefresher : CacheRefresherBase<PwaSettingsCacheRefresherNotification>
{
    internal static readonly Guid UniqueId = new("7e3c9a52-4b1d-4f6e-9a0c-5d2b8e61f3a7");

    private readonly PwaOptionsChangeTokenSource _changeToken;

    public PwaSettingsCacheRefresher(
        AppCaches appCaches,
        IEventAggregator eventAggregator,
        ICacheRefresherNotificationFactory factory,
        PwaOptionsChangeTokenSource changeToken)
        : base(appCaches, eventAggregator, factory) => _changeToken = changeToken;

    public override Guid RefresherUniqueId => UniqueId;

    public override string Name => "BaryoDev PWA settings";

    public override void RefreshAll()
    {
        _changeToken.Fire();
        base.RefreshAll();
    }
}

/// <summary>
/// Options built before the database was ready carry no stored values. Firing once at startup
/// makes the next read apply them.
/// </summary>
internal sealed class PwaSettingsStartupHandler(PwaOptionsChangeTokenSource changeToken)
    : INotificationHandler<UmbracoApplicationStartingNotification>
{
    public void Handle(UmbracoApplicationStartingNotification notification) => changeToken.Fire();
}
