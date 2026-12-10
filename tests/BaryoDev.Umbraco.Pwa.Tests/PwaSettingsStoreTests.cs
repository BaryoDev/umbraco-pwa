using System.Text.Json;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core.Cache;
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
        })).PostConfigure(null, options);

        JsonSerializer.Serialize(options).ShouldBe(before);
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
        public PwaStoredSettings Read() => document;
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
