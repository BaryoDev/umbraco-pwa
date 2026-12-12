using System.Data.Common;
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
    public void The_sync_key_table_has_the_hash_as_its_only_primary_key()
    {
        using var scope = _site.Resolve<IScopeProvider>().CreateScope(autoComplete: true);

        var keys = scope.Database
            .Fetch<dynamic>("SELECT name FROM pragma_table_info(@0) WHERE pk > 0 ORDER BY pk", PwaSyncKeyDto.TableName)
            .Select(r => (string)r.name)
            .ToList();

        keys.ShouldBe(["keyHash"]);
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
    public void A_claim_that_loses_the_race_to_the_constraint_returns_false()
    {
        var hash = NewHash();
        var store = new MissingFastPathStore(_site.Resolve<IScopeProvider>());
        var expires = DateTime.UtcNow.AddHours(1);
        store.TryClaim(hash, expires).ShouldBeTrue();

        var results = Enumerable.Range(0, 4).Select(_ => store.TryClaim(hash, expires)).ToList();

        results.ShouldAllBe(r => !r);
        Exists(hash).ShouldBeTrue();
    }

    [Fact]
    public void A_failure_that_leaves_no_row_is_rethrown()
    {
        var store = new FailingInsertStore(_site.Resolve<IScopeProvider>());

        Should.Throw<FakeDbException>(() => store.TryClaim(NewHash(), DateTime.UtcNow.AddHours(1)));
    }

    [Fact]
    public void A_claim_stands_when_the_callers_scope_rolls_back()
    {
        var hash = NewHash();
        var provider = _site.Resolve<IScopeProvider>();

        using (provider.CreateScope())
        {
            Store.TryClaim(hash, DateTime.UtcNow.AddHours(1)).ShouldBeTrue();
        }

        Exists(hash).ShouldBeTrue();
    }

    [Fact]
    public void A_duplicate_inside_a_callers_scope_does_not_poison_it()
    {
        var hash = NewHash();
        var provider = _site.Resolve<IScopeProvider>();
        Store.TryClaim(hash, DateTime.UtcNow.AddHours(1)).ShouldBeTrue();

        using var scope = provider.CreateScope();
        Store.TryClaim(hash, DateTime.UtcNow.AddHours(1)).ShouldBeFalse();
        scope.Complete();
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("zzzzzz0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n")]
    public void A_hash_that_is_not_64_lowercase_hex_is_refused(string hash)
    {
        Should.Throw<ArgumentException>(() => Store.TryClaim(hash, DateTime.UtcNow.AddHours(1)));
        Should.Throw<ArgumentException>(() => Store.Release(hash));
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

    [Fact]
    public void Configuration_turns_form_sync_on_and_lists_its_forms()
    {
        var options = Bind(new Dictionary<string, string?>
        {
            ["BaryoDev:Pwa:FormSync:Enabled"] = "true",
            ["BaryoDev:Pwa:FormSync:FormIds:0"] = "contact",
        });

        options.FormSync.Enabled.ShouldBeTrue();
        options.FormSync.FormIds.ShouldBe(["contact"]);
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

    private sealed class FakeDbException : DbException
    {
    }

    private sealed class MissingFastPathStore : PwaSyncKeyStore
    {
        public MissingFastPathStore(IScopeProvider scopeProvider) : base(scopeProvider) { }

        internal override bool ExistsFastPath(string keyHash) => false;
    }

    private sealed class FailingInsertStore : PwaSyncKeyStore
    {
        public FailingInsertStore(IScopeProvider scopeProvider) : base(scopeProvider) { }

        internal override void Insert(string keyHash, DateTime expiresAt) => throw new FakeDbException();
    }
}
