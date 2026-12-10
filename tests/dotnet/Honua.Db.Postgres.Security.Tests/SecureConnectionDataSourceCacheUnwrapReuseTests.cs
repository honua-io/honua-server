// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Honua.Db.Postgres.Security.Tests;

public sealed partial class SecureConnectionDataSourceCacheTests
{
    private const string BoundPool = "bound-id:reuse";
    private const string RotatedConnectionString = SampleConnectionString + ";Application Name=rotated";

    [SecurityTest]
    [UnitTest]
    public void UnwrapReuse_LastsFiveSecondsByDefault()
    {
        var clock = new PoolClock();
        using var cache = new SecureConnectionDataSourceCache(IdleConfiguration(), timeProvider: clock);
        using var unwrapped = cache.AcquireUnwrapped(BoundPool, SampleConnectionString, new UnwrapMark("stamp", cache.UnwrapClock()));

        clock.Advance(TimeSpan.FromSeconds(4));
        using var reused = cache.TryAcquireUnwrapped(BoundPool, "stamp");
        Assert.NotNull(reused);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.TryAcquireUnwrapped(BoundPool, "stamp"));
    }

    [SecurityTest]
    [UnitTest]
    public void UnwrapReuse_EndsOnTheWallClockWhenTheMonotonicClockIsFrozen()
    {
        var clock = new PoolClock();
        using var cache = new SecureConnectionDataSourceCache(ReuseConfiguration(), timeProvider: clock);
        using var unwrapped = cache.AcquireUnwrapped(BoundPool, SampleConnectionString, new UnwrapMark("stamp", cache.UnwrapClock()));

        clock.WallAhead = TimeSpan.FromSeconds(5);

        Assert.Null(cache.TryAcquireUnwrapped(BoundPool, "stamp"));
    }

    [SecurityTest]
    [UnitTest]
    public void UnwrapReuse_IsOffWhenSetToZero()
    {
        using var cache = new SecureConnectionDataSourceCache(ReuseConfiguration(seconds: 0));
        using var unwrapped = cache.AcquireUnwrapped(BoundPool, SampleConnectionString, new UnwrapMark("stamp", cache.UnwrapClock()));

        Assert.Null(cache.TryAcquireUnwrapped(BoundPool, "stamp"));
    }

    [SecurityTest]
    [UnitTest]
    public void UnwrapReuse_ReturnsTheSamePoolUntilTheWindowEnds_AndReuseDoesNotExtendIt()
    {
        var clock = new PoolClock();
        using var cache = new SecureConnectionDataSourceCache(ReuseConfiguration(), timeProvider: clock);
        using var unwrapped = cache.AcquireUnwrapped(BoundPool, SampleConnectionString, new UnwrapMark("stamp", cache.UnwrapClock()));

        clock.Advance(TimeSpan.FromSeconds(4));
        using var reused = cache.TryAcquireUnwrapped(BoundPool, "stamp");
        Assert.NotNull(reused);
        Assert.Same(unwrapped.DataSource, reused.DataSource);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.TryAcquireUnwrapped(BoundPool, "stamp"));
    }

    [SecurityTest]
    [UnitTest]
    public void UnwrapReuse_WindowRunsFromTheKeyServiceRequest_NotFromThePoolOpen()
    {
        var clock = new PoolClock();
        using var cache = new SecureConnectionDataSourceCache(ReuseConfiguration(), timeProvider: clock);
        var requested = new UnwrapMark("stamp", cache.UnwrapClock());

        clock.Advance(TimeSpan.FromSeconds(3));
        using var unwrapped = cache.AcquireUnwrapped(BoundPool, SampleConnectionString, requested);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var reused = cache.TryAcquireUnwrapped(BoundPool, "stamp");
        Assert.NotNull(reused);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.TryAcquireUnwrapped(BoundPool, "stamp"));
    }

    [SecurityTest]
    [UnitTest]
    public void UnwrapReuse_RefusesAnotherCiphertextAnotherPoolAndAnUnstampedPool()
    {
        using var cache = new SecureConnectionDataSourceCache(ReuseConfiguration(), timeProvider: new PoolClock());
        using var unwrapped = cache.AcquireUnwrapped(BoundPool, SampleConnectionString, new UnwrapMark("stamp", cache.UnwrapClock()));
        using var plain = cache.Acquire("bound-id:plain", SampleConnectionString, preservePrimarySchema: false);

        Assert.Null(cache.TryAcquireUnwrapped(BoundPool, "other-stamp"));
        Assert.Null(cache.TryAcquireUnwrapped("bound-id:elsewhere", "stamp"));
        Assert.Null(cache.TryAcquireUnwrapped("bound-id:plain", "stamp"));
    }

    [SecurityTest]
    [UnitTest]
    public void UnwrapReuse_EndsWhenTheCredentialRotatesOrTheConnectionIsRetired()
    {
        var id = Guid.NewGuid();
        var pool = "bound-id:" + id.ToString("D");
        using var cache = new SecureConnectionDataSourceCache(ReuseConfiguration(), timeProvider: new PoolClock());

        using var first = cache.AcquireUnwrapped(pool, SampleConnectionString, new UnwrapMark("stamp", cache.UnwrapClock()));
        using var rotated = cache.Acquire(pool, RotatedConnectionString, preservePrimarySchema: false);
        Assert.Null(cache.TryAcquireUnwrapped(pool, "stamp"));

        using var again = cache.AcquireUnwrapped(pool, RotatedConnectionString, new UnwrapMark("stamp-2", cache.UnwrapClock()));
        cache.RetireConnection(id, "registered");
        Assert.Null(cache.TryAcquireUnwrapped(pool, "stamp-2"));
    }

    [SecurityTest]
    [UnitTest]
    public async Task UnwrapReuse_PinsThePoolLikeAnyOtherLease()
    {
        var clock = new PoolClock();
        using var cache = new SecureConnectionDataSourceCache(ReuseConfiguration(), timeProvider: clock);
        using var unwrapped = cache.AcquireUnwrapped(BoundPool, SampleConnectionString, new UnwrapMark("stamp", cache.UnwrapClock()));
        using var reused = cache.TryAcquireUnwrapped(BoundPool, "stamp");
        Assert.NotNull(reused);
        unwrapped.Dispose();

        clock.Advance(TimeSpan.FromSeconds(30));
        await AssertUsableAsync(reused.DataSource);
        reused.Dispose();
        clock.Advance(TimeSpan.FromSeconds(10));
        await AssertDisposedAsync(reused.DataSource);
    }

    private static IConfiguration ReuseConfiguration(int seconds = 5) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Limits:Connections:ConnectionIdleLifetimeSeconds"] = "10",
            ["Limits:Connections:ConnectionPruningIntervalSeconds"] = "1",
            ["Limits:Connections:CredentialUnwrapReuseSeconds"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }).Build();
}
