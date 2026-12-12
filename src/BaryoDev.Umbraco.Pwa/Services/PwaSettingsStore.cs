using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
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
    public string? Orientation { get; set; }
}

internal sealed class PwaStoredOfflinePage
{
    public Guid? DocumentKey { get; set; }
}

internal sealed class PwaStoredIcons
{
    public Guid? MediaKey { get; set; }
}

internal sealed class PwaStoredSettings
{
    public long Revision { get; set; }
    public PwaStoredManifest Manifest { get; set; } = new();

    // Left out of the row when no page is chosen, so a site that never picks one stores what it always did.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PwaStoredOfflinePage? OfflinePage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PwaStoredIcons? Icons { get; set; }
    // The key of the offline page revision. Made once, shared by every server through this row, and
    // never returned by the API or logged.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RevisionSecret { get; set; }
}

internal readonly record struct PwaSaveResult(bool Conflict, long Revision);

internal interface IPwaSettingsStore
{
    /// <summary>
    /// The stored document, or an empty one. Never throws. <paramref name="read"/> is false when
    /// the read was skipped or failed, so the empty document says nothing about what is stored.
    /// </summary>
    PwaStoredSettings Read(out bool read);

    PwaStoredSettings Read() => Read(out _);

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
    private readonly IPwaIconResolver? _icons;

    public PwaSettingsStore(
        IKeyValueService keyValues,
        ICoreScopeProvider scopeProvider,
        IRuntimeState runtimeState,
        DistributedCache distributedCache,
        PwaOptionsChangeTokenSource changeToken,
        ILogger<PwaSettingsStore> logger,
        IPwaIconResolver? icons = null)
    {
        _icons = icons;
        _keyValues = keyValues;
        _scopeProvider = scopeProvider;
        _runtimeState = runtimeState;
        _distributedCache = distributedCache;
        _changeToken = changeToken;
        _logger = logger;
    }

    public PwaStoredSettings Read(out bool read)
    {
        read = false;
        if (_runtimeState.Level < RuntimeLevel.Run) return new PwaStoredSettings();

        try
        {
            var document = Parse(_keyValues.GetValue(Key));
            read = true;
            return document;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PWA stored settings could not be read.");
            return new PwaStoredSettings();
        }
    }

    // Two first saves write the identical string here, so the race is harmless. Every real change
    // then goes through the same compare as any other save.
    private string RowOrSeed()
    {
        var raw = _keyValues.GetValue(Key);
        if (raw is not null) return raw;

        var seed = JsonSerializer.Serialize(new PwaStoredSettings(), Json);
        _keyValues.SetValue(Key, seed);
        return seed;
    }

    public PwaSaveResult TrySave(PwaStoredSettings document, long expectedRevision)
    {
        PwaSaveResult result;
        using (var scope = _scopeProvider.CreateCoreScope(autoComplete: true))
        {
            var raw = RowOrSeed();
            var current = Parse(raw);
            if (current.Revision != expectedRevision) return new PwaSaveResult(true, current.Revision);

            var next = new PwaStoredSettings
            {
                Revision = current.Revision + 1,
                Manifest = document.Manifest ?? new PwaStoredManifest(),
                OfflinePage = KeyOrNull(document.OfflinePage),
                Icons = KeyOrNull(document.Icons),
            };
            next.RevisionSecret = string.IsNullOrWhiteSpace(current.RevisionSecret)
                ? (next.OfflinePage is not null ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) : null)
                : current.RevisionSecret;

            if (!_keyValues.TrySetValue(Key, raw, JsonSerializer.Serialize(next, Json)))
            {
                return new PwaSaveResult(true, Parse(_keyValues.GetValue(Key)).Revision);
            }

            result = new PwaSaveResult(false, next.Revision);
        }

        Announce();
        return result;
    }

    public void Reset()
    {
        var done = false;
        using (var scope = _scopeProvider.CreateCoreScope(autoComplete: true))
        {
            for (var attempt = 0; attempt < ResetAttempts && !done; attempt++)
            {
                var raw = RowOrSeed();
                var next = new PwaStoredSettings { Revision = Parse(raw).Revision + 1 };
                done = _keyValues.TrySetValue(Key, raw, JsonSerializer.Serialize(next, Json));
            }
        }

        if (!done) throw new InvalidOperationException("PWA stored settings could not be reset: the row kept changing.");

        Announce();
    }

    private const int ResetAttempts = 5;

    private static PwaStoredOfflinePage? KeyOrNull(PwaStoredOfflinePage? page) =>
        page?.DocumentKey is { } key && key != Guid.Empty ? new PwaStoredOfflinePage { DocumentKey = key } : null;

    private static PwaStoredIcons? KeyOrNull(PwaStoredIcons? icons) =>
        icons?.MediaKey is { } key && key != Guid.Empty ? new PwaStoredIcons { MediaKey = key } : null;

    private PwaStoredSettings Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new PwaStoredSettings();

        try
        {
            var document = JsonSerializer.Deserialize<PwaStoredSettings>(raw, Json);
            if (document is null) return new PwaStoredSettings();
            if (document.Revision < 0 || document.Revision == long.MaxValue)
            {
                _logger.LogWarning("PWA stored settings have an unusable revision and were ignored.");
                return new PwaStoredSettings();
            }

            document.Manifest ??= new PwaStoredManifest();
            document.OfflinePage = KeyOrNull(document.OfflinePage);
            document.Icons = KeyOrNull(document.Icons);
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
        _icons?.Forget();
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
    internal const int MaxFieldLength = 2000;

    private static readonly System.Text.RegularExpressions.Regex HexColour =
        new("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private readonly IPwaSettingsStore _store;
    private readonly PwaOptionsChangeTokenSource _changeToken;
    private readonly PwaConfiguredManifest _configured;
    private readonly IPwaOfflinePageResolver? _offlinePages;
    private readonly PwaOfflinePageWatch? _watch;
    private readonly IPwaIconResolver? _icons;
    private readonly PwaIconsWatch? _iconsWatch;
    private readonly ICoreScopeProvider? _scopeProvider;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly ILogger<PwaSettingsOverlay>? _logger;
    private int _retryPending;
    private readonly object _iconRetryLock = new();
    private Guid? _iconRetriedKey;
    private Timer? _retryTimer;
    private Task _secretWork = Task.CompletedTask;

    public PwaSettingsOverlay(
        IPwaSettingsStore store,
        PwaOptionsChangeTokenSource changeToken,
        PwaConfiguredManifest configured,
        IPwaOfflinePageResolver? offlinePages = null,
        PwaOfflinePageWatch? watch = null,
        ICoreScopeProvider? scopeProvider = null,
        IHostApplicationLifetime? lifetime = null,
        ILogger<PwaSettingsOverlay>? logger = null,
        IPwaIconResolver? icons = null,
        PwaIconsWatch? iconsWatch = null)
    {
        _icons = icons;
        _iconsWatch = iconsWatch;
        _scopeProvider = scopeProvider;
        _lifetime = lifetime;
        _logger = logger;
        _store = store;
        _changeToken = changeToken;
        _configured = configured;
        _offlinePages = offlinePages;
        _watch = watch;
    }

    /// <summary>How long after a skipped or failed read the options are rebuilt to try again.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    public void PostConfigure(string? name, PwaOptions options)
    {
        _configured.Set(options.Manifest);

        var stored = _store.Read(out var read);
        if (!read)
        {
            ScheduleRetry();
            return;
        }

        Apply(options.Manifest, stored.Manifest);
        ApplyOfflinePage(options.ServiceWorker, stored.OfflinePage?.DocumentKey, stored.RevisionSecret);
        ApplyIcons(options.Manifest, stored.Icons?.MediaKey);

        if (stored.OfflinePage is not null && string.IsNullOrWhiteSpace(stored.RevisionSecret)) QueueSecret();
    }

    // Unusable media leaves the configured icons as they were. A maskable icon the editor listed in
    // configuration stays after the two made from the image, since none is made here.
    private void ApplyIcons(PwaManifestOptions target, Guid? key)
    {
        if (_icons is null) return;

        if (key is not { } mediaKey)
        {
            lock (_iconRetryLock) _iconRetriedKey = null;
            _iconsWatch?.Watch(null);
            return;
        }

        var found = _icons.Resolve(mediaKey);
        _iconsWatch?.Watch(mediaKey, found.PathIds);

        // One more try for a lookup that threw, never a loop: a second failure in a row for the
        // same key waits. Choosing another key starts over.
        bool retry = false;
        lock (_iconRetryLock)
        {
            if (found.Transient)
            {
                if (_iconRetriedKey != mediaKey)
                {
                    _iconRetriedKey = mediaKey;
                    retry = true;
                }
            }
            else
            {
                _iconRetriedKey = null;
            }
        }

        if (retry) ScheduleRetry();

        if (!found.Ok) return;

        var maskable = target.Icons
            .Where(i => i.Purpose?.Contains("maskable", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();

        target.Icons = found.Files
            .Where(f => f.Purpose == PwaMediaIcons.AnyPurpose)
            .Select(f => new PwaIcon { Src = f.Src, Sizes = f.Sizes, Type = f.Type, Purpose = f.Purpose, FromMedia = true })
            .Concat(maskable)
            .ToList();
    }

    private int _secretPending;

    /// <summary>Completes when the most recently queued secret work has finished.</summary>
    internal Task SecretWork => Volatile.Read(ref _secretWork);

    // Off the thread that is building options, and without its execution context, so Umbraco's
    // ambient scope does not follow it. The work makes its own scope.
    private void QueueSecret()
    {
        if (_lifetime?.ApplicationStopping.IsCancellationRequested == true) return;
        if (Interlocked.CompareExchange(ref _secretPending, 1, 0) != 0) return;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _secretWork, done.Task);

        AsyncFlowControl? suppressed = ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.SuppressFlow();
        try
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (_lifetime?.ApplicationStopping.IsCancellationRequested == true) return;

                    using var scope = _scopeProvider?.CreateCoreScope(autoComplete: true);
                    EnsureSecret();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "The PWA revision secret could not be stored.");
                }
                finally
                {
                    Volatile.Write(ref _secretPending, 0);
                    done.TrySetResult();
                }
            }, null);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _secretPending, 0);
            done.TrySetResult();
            _logger?.LogWarning(ex, "The PWA revision secret could not be queued.");
        }
        finally
        {
            suppressed?.Undo();
        }
    }

    /// <summary>
    /// Gives a stored page a revision secret through the store's compare-and-set save. A server that
    /// loses the race finds the winner's secret on the next read and stops, so all end with one value.
    /// </summary>
    internal void EnsureSecret()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var stored = _store.Read(out var read);
            if (!read || stored.OfflinePage is null || !string.IsNullOrWhiteSpace(stored.RevisionSecret)) return;

            if (!_store.TrySave(stored, stored.Revision).Conflict) return;
        }
    }

    // A page that no longer resolves is ignored silently and the fallback stays whatever appsettings
    // said, so a dead URL never reaches the worker.
    private void ApplyOfflinePage(PwaServiceWorkerOptions target, Guid? key, string? secret)
    {
        if (_offlinePages is null) return;

        var page = key is { } k ? _offlinePages.Resolve(k) : null;
        _watch?.Watch(key, page?.PathIds ?? [], page?.Failed == true);

        if (page is not { Resolved: true, Url: { } url }) return;

        target.NavigationFallback = url;
        target.NavigationFallbackUpdated = page.Updated;
        target.NavigationFallbackSecret = secret;
        target.NavigationFallbackSettled = _watch?.Settled ?? true;
        target.PrecacheFallbackAssets = true;
    }

    private void ScheduleRetry()
    {
        if (Interlocked.CompareExchange(ref _retryPending, 1, 0) != 0) return;

        _retryTimer = new Timer(_ =>
        {
            Interlocked.Exchange(ref _retryTimer, null)?.Dispose();
            Volatile.Write(ref _retryPending, 0);
            _changeToken.Fire();
        }, null, RetryDelay, Timeout.InfiniteTimeSpan);
    }

    internal static bool IsSane(PwaManifestField field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxFieldLength) return false;

        return field switch
        {
            PwaManifestField.StartUrl => value[0] == '/'
                && !value.StartsWith("//", StringComparison.Ordinal)
                && !value.Contains('\\')
                && !value.Any(PwaAssetGenerator.IsSpaceOrControl)
                && !PwaAssetGenerator.HasForeignScheme(value),
            PwaManifestField.Display => PwaInstallService.KnownDisplayModes.Contains(value),
            PwaManifestField.Orientation => PwaAssetGenerator.CleanOrientation(value) is not null,
            PwaManifestField.ThemeColor or PwaManifestField.BackgroundColor => HexColour.IsMatch(value),
            _ => true,
        };
    }

    internal static void Apply(PwaManifestOptions target, PwaStoredManifest stored)
    {
        if (IsSane(PwaManifestField.Name, stored.Name)) target.Name = stored.Name!;
        if (IsSane(PwaManifestField.ShortName, stored.ShortName)) target.ShortName = stored.ShortName!;
        if (IsSane(PwaManifestField.Description, stored.Description)) target.Description = stored.Description!;
        if (IsSane(PwaManifestField.ThemeColor, stored.ThemeColor)) target.ThemeColor = stored.ThemeColor!;
        if (IsSane(PwaManifestField.BackgroundColor, stored.BackgroundColor)) target.BackgroundColor = stored.BackgroundColor!;
        if (IsSane(PwaManifestField.Display, stored.Display)) target.Display = stored.Display!;
        if (IsSane(PwaManifestField.StartUrl, stored.StartUrl)) target.StartUrl = stored.StartUrl!;
        if (IsSane(PwaManifestField.Orientation, stored.Orientation)) target.Orientation = stored.Orientation!;
    }
}

/// <summary>
/// The manifest fields the settings screen edits, as every option source except the stored overlay
/// left them. Replaced whole on each options build.
/// </summary>
internal sealed class PwaConfiguredManifest
{
    private PwaStoredManifest _values = new();

    public PwaStoredManifest Values => Volatile.Read(ref _values);

    public void Set(PwaManifestOptions m) => Volatile.Write(ref _values, new PwaStoredManifest
    {
        Name = m.Name,
        ShortName = m.ShortName,
        Description = m.Description,
        ThemeColor = m.ThemeColor,
        BackgroundColor = m.BackgroundColor,
        Display = m.Display,
        StartUrl = m.StartUrl,
        Orientation = m.Orientation,
    });

    public void CopyTo(PwaManifestOptions target)
    {
        var v = Values;
        target.Name = v.Name;
        target.ShortName = v.ShortName;
        target.Description = v.Description;
        target.ThemeColor = v.ThemeColor;
        target.BackgroundColor = v.BackgroundColor;
        target.Display = v.Display;
        target.StartUrl = v.StartUrl;
        target.Orientation = v.Orientation;
    }
}

internal enum PwaManifestField { Name, ShortName, Description, ThemeColor, BackgroundColor, Display, StartUrl, Orientation }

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

    private readonly PwaOptionsRebuilder _rebuilder;

    public PwaSettingsCacheRefresher(
        AppCaches appCaches,
        IEventAggregator eventAggregator,
        ICacheRefresherNotificationFactory factory,
        PwaOptionsRebuilder rebuilder,
        IPwaIconResolver? icons = null)
        : base(appCaches, eventAggregator, factory)
    {
        _rebuilder = rebuilder;
        _icons = icons;
    }

    private readonly IPwaIconResolver? _icons;

    public override Guid RefresherUniqueId => UniqueId;

    public override string Name => "BaryoDev PWA settings";

    public override void RefreshAll()
    {
        _icons?.Forget();
        _rebuilder.RebuildNowAndAgain();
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
