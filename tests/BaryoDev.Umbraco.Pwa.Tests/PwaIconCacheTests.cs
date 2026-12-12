using BaryoDev.Umbraco.Pwa.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace BaryoDev.Umbraco.Pwa.Tests;

public class PwaIconCacheTests
{
    [Fact]
    public async Task A_lookup_that_began_before_forget_is_not_remembered()
    {
        var sources = new BlockingSource();
        var resolver = new PwaIconResolver(sources, null!, NullLogger<PwaIconResolver>.Instance);
        var key = Guid.NewGuid();

        var lookup = Task.Run(() => resolver.Resolve(key));
        sources.Started.Wait(TimeSpan.FromSeconds(20)).ShouldBeTrue();

        resolver.Forget();
        sources.Release.Set();
        await lookup;

        sources.Calls.ShouldBe(1);
        resolver.Resolve(key);
        sources.Calls.ShouldBe(2);
    }

    [Fact]
    public void A_lookup_with_no_forget_in_between_is_remembered()
    {
        var sources = new BlockingSource();
        sources.Release.Set();
        var resolver = new PwaIconResolver(sources, null!, NullLogger<PwaIconResolver>.Instance);
        var key = Guid.NewGuid();

        resolver.Resolve(key);
        resolver.Resolve(key);

        sources.Calls.ShouldBe(1);
    }

    private sealed class BlockingSource : IPwaIconSourceResolver
    {
        public readonly ManualResetEventSlim Started = new();
        public readonly ManualResetEventSlim Release = new();
        public int Calls;

        public PwaIconSource Resolve(Guid mediaKey)
        {
            var call = Interlocked.Increment(ref Calls);
            if (call == 1)
            {
                Started.Set();
                Release.Wait(TimeSpan.FromSeconds(20));
            }

            return new PwaIconSource(null, "That media item no longer exists.", null);
        }
    }
}
