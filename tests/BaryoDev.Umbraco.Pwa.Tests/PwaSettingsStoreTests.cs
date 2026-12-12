using System.Reflection;
using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;

namespace BaryoDev.Umbraco.Pwa.Tests;

/// <summary>
/// The overlay on its own, with no host. A stored value reaching a real manifest is covered by
/// <see cref="PwaSettingsEndToEndTests"/>.
/// </summary>
public class PwaSettingsOverlayTests
{
    private static PwaManifestOptions Configured() => new()
    {
        Name = "From appsettings",
        ShortName = "Config",
        Description = "Config description",
        ThemeColor = "#111111",
        BackgroundColor = "#222222",
        Display = "minimal-ui",
        StartUrl = "/start",
    };

    [Fact]
    public void A_stored_field_replaces_the_configured_one()
    {
        var manifest = Configured();

        PwaSettingsOverlay.Apply(manifest, new PwaStoredManifest { Name = "Stored", ThemeColor = "#abcdef" });

        manifest.Name.ShouldBe("Stored");
        manifest.ThemeColor.ShouldBe("#abcdef");
        manifest.ShortName.ShouldBe("Config");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_null_or_blank_stored_field_keeps_the_configured_value(string? stored)
    {
        var manifest = Configured();

        PwaSettingsOverlay.Apply(manifest, new PwaStoredManifest
        {
            Name = stored,
            ShortName = stored,
            Description = stored,
            ThemeColor = stored,
            BackgroundColor = stored,
            Display = stored,
            StartUrl = stored,
        });

        JsonSerializer.Serialize(manifest).ShouldBe(JsonSerializer.Serialize(Configured()));
    }

    [Fact]
    public void The_overlay_changes_nothing_outside_the_manifest()
    {
        var options = new PwaOptions { Manifest = Configured(), MaxReportsPerMinute = 7 };
        var before = JsonSerializer.Serialize(new PwaOptions { Manifest = Configured(), MaxReportsPerMinute = 7 });

        new PwaSettingsOverlay(new FixedStore(new PwaStoredSettings
        {
            Revision = 3,
            Manifest = new PwaStoredManifest(),
        }), new PwaOptionsChangeTokenSource(), new PwaConfiguredManifest()).PostConfigure(null, options);

        JsonSerializer.Serialize(options).ShouldBe(before);
    }

    public static TheoryData<string, string?> UnsaneFields => new()
    {
        { nameof(PwaStoredManifest.StartUrl), "https://evil.example/" },
        { nameof(PwaStoredManifest.StartUrl), "//evil.example/" },
        { nameof(PwaStoredManifest.StartUrl), "javascript:alert(1)" },
        { nameof(PwaStoredManifest.StartUrl), "relative" },
        { nameof(PwaStoredManifest.StartUrl), "/a b" },
        { nameof(PwaStoredManifest.StartUrl), "/a\tb" },
        { nameof(PwaStoredManifest.Display), "sideways" },
        { nameof(PwaStoredManifest.ThemeColor), "red" },
        { nameof(PwaStoredManifest.ThemeColor), "#12345" },
        { nameof(PwaStoredManifest.BackgroundColor), "#gggggg" },
        { nameof(PwaStoredManifest.Name), new string('x', 2001) },
        { nameof(PwaStoredManifest.Description), new string('x', 2001) },
    };

    [Theory]
    [MemberData(nameof(UnsaneFields))]
    public void An_unsane_stored_field_falls_back_while_a_sane_sibling_still_applies(string field, string? value)
    {
        var manifest = Configured();
        var stored = new PwaStoredManifest { ShortName = "Sibling" };
        typeof(PwaStoredManifest).GetProperty(field)!.SetValue(stored, value);

        PwaSettingsOverlay.Apply(manifest, stored);

        var expected = Configured();
        expected.ShortName = "Sibling";
        JsonSerializer.Serialize(manifest).ShouldBe(JsonSerializer.Serialize(expected));
    }

    [Theory]
    [InlineData("/app")]
    [InlineData("/app?x=1")]
    public void A_path_on_this_site_is_a_sane_start_url(string value) =>
        PwaSettingsOverlay.IsSane(PwaManifestField.StartUrl, value).ShouldBeTrue();

    [Theory]
    [InlineData("#abc")]
    [InlineData("#A1b2C3")]
    public void A_short_or_long_hex_colour_is_sane(string value) =>
        PwaSettingsOverlay.IsSane(PwaManifestField.ThemeColor, value).ShouldBeTrue();

    [Theory]
    [InlineData("standalone")]
    [InlineData("fullscreen")]
    [InlineData("minimal-ui")]
    [InlineData("browser")]
    public void The_display_modes_the_package_knows_are_sane(string value) =>
        PwaSettingsOverlay.IsSane(PwaManifestField.Display, value).ShouldBeTrue();

    [Fact]
    public void A_skipped_read_is_retried_and_the_stored_value_then_appears()
    {
        var store = new ScriptedStore { Available = false };
        var source = new PwaOptionsChangeTokenSource();
        var overlay = new PwaSettingsOverlay(store, source, new PwaConfiguredManifest()) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        var fired = new TaskCompletionSource();
        source.GetChangeToken().RegisterChangeCallback(_ => fired.TrySetResult(), null);

        var first = new PwaOptions();
        overlay.PostConfigure(null, first);
        first.Manifest.Name.ShouldNotBe("Stored");

        fired.Task.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        store.Available = true;
        var second = new PwaOptions();
        overlay.PostConfigure(null, second);

        second.Manifest.Name.ShouldBe("Stored");
        store.Reads.ShouldBe(2);
    }

    [Fact]
    public void The_configured_values_are_kept_without_the_stored_overlay_even_when_the_read_is_skipped()
    {
        var holder = new PwaConfiguredManifest();
        var overlay = new PwaSettingsOverlay(
            new ScriptedStore { Available = false }, new PwaOptionsChangeTokenSource(), holder)
        { RetryDelay = TimeSpan.FromHours(1) };
        var options = new PwaOptions { Manifest = Configured() };

        overlay.PostConfigure(null, options);
        holder.Values.Name.ShouldBe("From appsettings");

        var readable = new PwaSettingsOverlay(
            new ScriptedStore { Available = true }, new PwaOptionsChangeTokenSource(), holder);
        var next = new PwaOptions { Manifest = Configured() };
        readable.PostConfigure(null, next);

        next.Manifest.Name.ShouldBe("Stored");
        holder.Values.Name.ShouldBe("From appsettings");
    }

    [Fact]
    public void Only_one_retry_is_pending_however_many_reads_fail()
    {
        var store = new ScriptedStore { Available = false };
        var source = new PwaOptionsChangeTokenSource();
        var overlay = new PwaSettingsOverlay(store, source, new PwaConfiguredManifest()) { RetryDelay = TimeSpan.FromMilliseconds(100) };
        var fires = 0;
        source.GetChangeToken().RegisterChangeCallback(_ => Interlocked.Increment(ref fires), null);

        for (var i = 0; i < 5; i++) overlay.PostConfigure(null, new PwaOptions());

        // A fixed sleep lost to a busy runner: the timer callback waits for a pool thread while
        // other test classes boot Umbraco. Wait for the first fire, then give a second one time
        // to show up if it was ever scheduled.
        SpinWait.SpinUntil(() => Volatile.Read(ref fires) > 0, TimeSpan.FromSeconds(20)).ShouldBeTrue();
        Thread.Sleep(600);

        fires.ShouldBe(1);
    }

    [Fact]
    public void A_changed_icon_key_gets_its_own_retry_after_a_transient_failure()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var source = new PwaOptionsChangeTokenSource();
        var key = (Guid?)a;
        var overlay = new PwaSettingsOverlay(new IconStore(() => key), source, new PwaConfiguredManifest(), icons: new TransientIcons())
        { RetryDelay = TimeSpan.FromMilliseconds(20) };
        var fires = 0;
        void Watch() => source.GetChangeToken().RegisterChangeCallback(_ =>
        {
            Interlocked.Increment(ref fires);
            Watch();
        }, null);
        Watch();

        overlay.PostConfigure(null, new PwaOptions());
        SpinWait.SpinUntil(() => Volatile.Read(ref fires) == 1, TimeSpan.FromSeconds(20)).ShouldBeTrue();

        overlay.PostConfigure(null, new PwaOptions());
        Thread.Sleep(300);
        fires.ShouldBe(1);

        key = b;
        overlay.PostConfigure(null, new PwaOptions());
        SpinWait.SpinUntil(() => Volatile.Read(ref fires) == 2, TimeSpan.FromSeconds(20)).ShouldBeTrue();
    }

    private sealed class TransientIcons : IPwaIconResolver
    {
        public PwaMediaIcons Resolve(Guid mediaKey) => new(null, "later", [], true);
        public PwaMediaIcons Check(Guid mediaKey) => Resolve(mediaKey);

        public void Forget()
        {
        }
    }

    private sealed class IconStore(Func<Guid?> key) : IPwaSettingsStore
    {
        public PwaStoredSettings Read(out bool read)
        {
            read = true;
            return new PwaStoredSettings { Icons = key() is { } k ? new PwaStoredIcons { MediaKey = k } : null };
        }

        public PwaSaveResult TrySave(PwaStoredSettings d, long expectedRevision) => throw new NotSupportedException();
        public void Reset() => throw new NotSupportedException();
    }

    [Fact]
    public void A_good_read_schedules_no_retry()
    {
        var store = new ScriptedStore { Available = true };
        var source = new PwaOptionsChangeTokenSource();
        var overlay = new PwaSettingsOverlay(store, source, new PwaConfiguredManifest()) { RetryDelay = TimeSpan.FromMilliseconds(20) };
        var fires = 0;
        source.GetChangeToken().RegisterChangeCallback(_ => Interlocked.Increment(ref fires), null);

        overlay.PostConfigure(null, new PwaOptions());
        Thread.Sleep(300);

        fires.ShouldBe(0);
    }

    [Fact]
    public void The_startup_handler_fires_the_change_token()
    {
        var source = new PwaOptionsChangeTokenSource();
        var token = source.GetChangeToken();

        new PwaSettingsStartupHandler(source).Handle(null!);

        token.HasChanged.ShouldBeTrue();
    }

    private sealed class ScriptedStore : IPwaSettingsStore
    {
        public bool Available { get; set; }
        public int Reads;

        public PwaStoredSettings Read(out bool read)
        {
            Interlocked.Increment(ref Reads);
            read = Available;
            return Available
                ? new PwaStoredSettings { Manifest = new PwaStoredManifest { Name = "Stored" } }
                : new PwaStoredSettings();
        }

        public PwaSaveResult TrySave(PwaStoredSettings d, long expectedRevision) => throw new NotSupportedException();
        public void Reset() => throw new NotSupportedException();
    }

    [Fact]
    public void Firing_the_change_token_source_signals_each_token_once()
    {
        var source = new PwaOptionsChangeTokenSource();
        var first = source.GetChangeToken();
        var calls = 0;
        using var registration = first.RegisterChangeCallback(_ => calls++, null);

        source.Fire();

        first.HasChanged.ShouldBeTrue();
        calls.ShouldBe(1);
        source.GetChangeToken().HasChanged.ShouldBeFalse();
    }

    private sealed class FixedStore(PwaStoredSettings document) : IPwaSettingsStore
    {
        public PwaStoredSettings Read(out bool read)
        {
            read = true;
            return document;
        }

        public PwaSaveResult TrySave(PwaStoredSettings d, long expectedRevision) => throw new NotSupportedException();
        public void Reset() => throw new NotSupportedException();
    }
}

/// <summary>
/// The store, the overlay and the change notice against a real Umbraco on SQLite. Every test
/// leaves the stored row cleared, because the site is shared with the rest of the suite.
/// </summary>
[Collection(UmbracoCollection.Name)]
public class PwaSettingsEndToEndTests : IDisposable
{
    private readonly UmbracoSiteFixture _site;
    private readonly IPwaSettingsStore _store;

    public PwaSettingsEndToEndTests(UmbracoSiteFixture site)
    {
        _site = site;
        _store = site.Resolve<IPwaSettingsStore>();
        _store.Reset();
    }

    public void Dispose() => _store.Reset();

    private async Task<JsonElement> ManifestAsync()
    {
        var body = await _site.Client.GetStringAsync("/manifest.webmanifest");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<string> ManifestBodyAsync() =>
        await _site.Client.GetStringAsync("/manifest.webmanifest");

    private static PwaStoredSettings Doc(Action<PwaStoredManifest> set)
    {
        var document = new PwaStoredSettings();
        set(document.Manifest);
        return document;
    }

    [Fact]
    public async Task A_stored_name_appears_in_the_manifest_without_a_restart()
    {
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Fixture Site");

        var result = _store.TrySave(Doc(m => m.Name = "Stored Name"), _store.Read().Revision);

        result.Conflict.ShouldBeFalse();
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Stored Name");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_null_or_blank_stored_name_falls_back_to_appsettings(string? stored)
    {
        _store.TrySave(Doc(m => m.Name = stored), _store.Read().Revision);

        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Fixture Site");
    }

    [Fact]
    public async Task Reset_returns_the_manifest_to_appsettings()
    {
        _store.TrySave(Doc(m => m.Name = "Stored Name"), _store.Read().Revision);
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Stored Name");

        _store.Reset();

        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Fixture Site");
    }

    [Fact]
    public async Task A_malformed_stored_row_is_ignored_and_the_manifest_still_serves()
    {
        _site.Resolve<IKeyValueService>().SetValue(PwaSettingsStore.Key, "{ not json");
        _site.Resolve<CacheRefresherCollection>()[PwaSettingsCacheRefresher.UniqueId]!.RefreshAll();

        _store.Read().Manifest.Name.ShouldBeNull();
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Fixture Site");
    }

    [Fact]
    public void A_negative_revision_row_is_ignored()
    {
        var json = JsonSerializer.Serialize(new { revision = -5, manifest = new { name = "Bad" } });
        _site.Resolve<IKeyValueService>().SetValue(PwaSettingsStore.Key, json);

        var document = _store.Read();

        document.Manifest.Name.ShouldBeNull();
        document.Revision.ShouldBe(0);
    }

    [Fact]
    public void A_revision_at_the_maximum_is_ignored_and_saving_over_it_does_not_throw()
    {
        var json = JsonSerializer.Serialize(new { revision = long.MaxValue, manifest = new { name = "Bad" } });
        _site.Resolve<IKeyValueService>().SetValue(PwaSettingsStore.Key, json);

        var result = _store.TrySave(Doc(m => m.Name = "Fresh"), 0);

        result.Conflict.ShouldBeFalse();
        _store.Read().Manifest.Name.ShouldBe("Fresh");
    }

    [Fact]
    public void Two_first_saves_from_revision_zero_give_one_success_and_one_conflict()
    {
        _site.Resolve<IKeyValueService>().SetValue(PwaSettingsStore.Key, "");

        var first = _store.TrySave(Doc(m => m.Name = "First"), 0);
        var second = _store.TrySave(Doc(m => m.Name = "Second"), 0);

        first.Conflict.ShouldBeFalse();
        second.Conflict.ShouldBeTrue();
        _store.Read().Manifest.Name.ShouldBe("First");
    }

    [Fact]
    public void Reset_after_a_save_clears_the_fields_and_moves_the_revision()
    {
        var saved = _store.TrySave(Doc(m => { m.Name = "Stored"; m.Display = "fullscreen"; }), _store.Read().Revision);

        _store.Reset();

        var after = _store.Read();
        after.Manifest.Name.ShouldBeNull();
        after.Manifest.Display.ShouldBeNull();
        after.Revision.ShouldBeGreaterThan(saved.Revision);
    }

    // The messenger path through DistributedCache.RefreshAll is not covered here: it cannot be
    // observed from a test. This proves the local half, that a save reaches the live options.
    [Fact]
    public void A_save_makes_the_next_options_monitor_read_see_the_value()
    {
        var monitor = _site.Resolve<IOptionsMonitor<PwaOptions>>();
        monitor.CurrentValue.Manifest.Name.ShouldBe("Fixture Site");

        _store.TrySave(Doc(m => m.Name = "Saved"), _store.Read().Revision);

        monitor.CurrentValue.Manifest.Name.ShouldBe("Saved");
    }

    [Fact]
    public async Task Saving_with_a_stale_revision_is_a_conflict_and_changes_nothing()
    {
        var saved = _store.TrySave(Doc(m => m.Name = "First"), _store.Read().Revision);
        saved.Conflict.ShouldBeFalse();

        var stale = _store.TrySave(Doc(m => m.Name = "Second"), saved.Revision - 1);

        stale.Conflict.ShouldBeTrue();
        stale.Revision.ShouldBe(saved.Revision);
        _store.Read().Manifest.Name.ShouldBe("First");
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("First");
    }

    [Fact]
    public void A_save_that_loses_the_compare_returns_the_revision_now_stored()
    {
        var keyValues = _site.Resolve<IKeyValueService>();
        var racing = DispatchProxy.Create<IKeyValueService, RacingKeyValueService>();
        var proxy = (RacingKeyValueService)(object)racing;
        proxy.Inner = keyValues;
        var store = new PwaSettingsStore(
            racing,
            _site.Resolve<ICoreScopeProvider>(),
            _site.Resolve<IRuntimeState>(),
            _site.Resolve<DistributedCache>(),
            _site.Resolve<PwaOptionsChangeTokenSource>(),
            _site.Resolve<ILogger<PwaSettingsStore>>());
        var start = _store.Read().Revision;
        proxy.BeforeCompare = () => keyValues.SetValue(
            PwaSettingsStore.Key,
            JsonSerializer.Serialize(new { revision = start + 7, manifest = new { name = "Other" } }));

        var result = store.TrySave(Doc(m => m.Name = "Mine"), start);

        result.Conflict.ShouldBeTrue();
        result.Revision.ShouldBe(start + 7);
    }

    public class RacingKeyValueService : DispatchProxy
    {
        public IKeyValueService Inner { get; set; } = null!;
        public Action? BeforeCompare { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IKeyValueService.TrySetValue))
            {
                var before = BeforeCompare;
                BeforeCompare = null;
                before?.Invoke();
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    [Fact]
    public async Task The_cache_refresher_makes_the_options_monitor_rebuild()
    {
        var monitor = _site.Resolve<IOptionsMonitor<PwaOptions>>();
        monitor.CurrentValue.Manifest.Name.ShouldBe("Fixture Site");

        var json = JsonSerializer.Serialize(new
        {
            revision = 99,
            manifest = new { name = "Written Elsewhere" },
        });
        _site.Resolve<IKeyValueService>().SetValue(PwaSettingsStore.Key, json);
        monitor.CurrentValue.Manifest.Name.ShouldBe("Fixture Site");

        _site.Resolve<CacheRefresherCollection>()[PwaSettingsCacheRefresher.UniqueId]!.RefreshAll();

        monitor.CurrentValue.Manifest.Name.ShouldBe("Written Elsewhere");
        (await ManifestAsync()).GetProperty("name").GetString().ShouldBe("Written Elsewhere");
    }

    [Fact]
    public async Task With_nothing_stored_the_manifest_is_the_one_appsettings_alone_produce()
    {
        var configured = _site.Resolve<IConfiguration>()
            .GetSection(PwaOptions.SectionName).Get<PwaOptions>() ?? new PwaOptions();
        var expected = new PwaAssetGenerator(new StaticOptionsMonitor(configured)).Manifest();

        (await ManifestBodyAsync()).ShouldBe(expected);
    }

    private sealed class StaticOptionsMonitor(PwaOptions value) : IOptionsMonitor<PwaOptions>
    {
        public PwaOptions CurrentValue { get; } = value;
        public PwaOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PwaOptions, string?> listener) => null;
    }
}
