using BaryoDev.Umbraco.Pwa.Persistence;
using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Umbraco.Cms.Infrastructure.Scoping;

namespace BaryoDev.Umbraco.Pwa.Tests;

[Collection(UmbracoCollection.Name)]
public class PwaSyncKeyTests
{
    private readonly UmbracoSiteFixture _site;

    public PwaSyncKeyTests(UmbracoSiteFixture site) => _site = site;

    private IPwaSyncKeyStore Store => _site.Resolve<IPwaSyncKeyStore>();

    private static string NewHash() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    private bool Exists(string hash)
    {
        using var scope = _site.Resolve<IScopeProvider>().CreateScope(autoComplete: true);
        return scope.Database.ExecuteScalar<int>(
            $"SELECT COUNT(*) FROM {PwaSyncKeyDto.TableName} WHERE keyHash = @hash", new { hash }) > 0;
    }

    [Fact]
    public void The_migration_created_the_sync_key_table_with_two_columns_only()
    {
        using var scope = _site.Resolve<IScopeProvider>().CreateScope(autoComplete: true);

        var columns = scope.Database
            .Fetch<dynamic>("SELECT name FROM pragma_table_info(@0) ORDER BY cid", PwaSyncKeyDto.TableName)
            .Select(r => (string)r.name)
            .ToList();

        columns.ShouldBe(["keyHash", "expiresAt"]);
    }

    [Fact]
    public void Claiming_the_same_hash_twice_succeeds_once()
    {
        var hash = NewHash();
        var expires = DateTime.UtcNow.AddHours(1);

        Store.TryClaim(hash, expires).ShouldBeTrue();
        Store.TryClaim(hash, expires).ShouldBeFalse();
    }

    [Fact]
    public void Two_different_hashes_both_claim()
    {
        var expires = DateTime.UtcNow.AddHours(1);

        Store.TryClaim(NewHash(), expires).ShouldBeTrue();
        Store.TryClaim(NewHash(), expires).ShouldBeTrue();
    }

    [Fact]
    public void A_released_hash_can_be_claimed_again()
    {
        var hash = NewHash();
        var expires = DateTime.UtcNow.AddHours(1);
        Store.TryClaim(hash, expires).ShouldBeTrue();

        Store.Release(hash);

        Store.TryClaim(hash, expires).ShouldBeTrue();
    }

    [Fact]
    public void Deleting_expired_rows_keeps_the_unexpired_ones()
    {
        var expired = NewHash();
        var live = NewHash();
        Store.TryClaim(expired, DateTime.UtcNow.AddHours(-1)).ShouldBeTrue();
        Store.TryClaim(live, DateTime.UtcNow.AddHours(1)).ShouldBeTrue();

        var deleted = Store.DeleteExpired(DateTime.UtcNow);

        deleted.ShouldBeGreaterThanOrEqualTo(1);
        Exists(expired).ShouldBeFalse();
        Exists(live).ShouldBeTrue();
    }

    [Fact]
    public async Task The_retention_job_removes_expired_rows_and_keeps_live_ones()
    {
        var expired = NewHash();
        var live = NewHash();
        Store.TryClaim(expired, DateTime.UtcNow.AddDays(-2)).ShouldBeTrue();
        Store.TryClaim(live, DateTime.UtcNow.AddDays(2)).ShouldBeTrue();

        await new PwaSyncKeyRetentionJob(Store).RunForTestsAsync();

        Exists(expired).ShouldBeFalse();
        Exists(live).ShouldBeTrue();
    }

    [Fact]
    public void The_form_sync_options_default_to_off_with_72_hours()
    {
        var options = new PwaOptions().FormSync;

        options.Enabled.ShouldBeFalse();
        options.FormIds.ShouldBeEmpty();
        options.MaxAgeHours.ShouldBe(72);
        options.TokenLifetimeHours.ShouldBe(72);
    }

    [Fact]
    public void Unset_configuration_leaves_form_sync_off()
    {
        var options = Bind(new Dictionary<string, string?>());

        options.FormSync.Enabled.ShouldBeFalse();
        options.FormSync.FormIds.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(72, 72)]
    [InlineData(720, 720)]
    [InlineData(5000, 720)]
    public void Max_age_and_token_lifetime_are_read_within_one_to_720_hours(int configured, int expected)
    {
        var options = new PwaFormSyncOptions { MaxAgeHours = configured, TokenLifetimeHours = configured };

        PwaFormSyncLimits.MaxAge(options).ShouldBe(TimeSpan.FromHours(expected));
        PwaFormSyncLimits.TokenLifetime(options).ShouldBe(TimeSpan.FromHours(expected));
    }

    private static PwaOptions Bind(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var options = new PwaOptions();
        configuration.GetSection(PwaOptions.SectionName).Bind(options);
        return options;
    }
}
