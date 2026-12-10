// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed class PostgresStorageMappedFirstPageTotalMemoryTests
{
    private const int Limit = PostgresStorageMappedFeatureReader.MaxRememberedSources;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private static ConcurrentDictionary<string, long> Remembered(int fresh, int expired)
    {
        var now = Environment.TickCount64;
        var remembered = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        for (var index = 0; index < fresh; index++)
        {
            remembered[string.Create(CultureInfo.InvariantCulture, $"fresh-{index}")] = now;
        }

        for (var index = 0; index < expired; index++)
        {
            remembered[string.Create(CultureInfo.InvariantCulture, $"expired-{index}")] = now - (long)Lifetime.TotalMilliseconds;
        }

        return remembered;
    }

    private static void DropExpired(ConcurrentDictionary<string, long> remembered) =>
        PostgresStorageMappedFeatureReader.DropExpired(remembered, static at => at, Lifetime);

    [Fact]
    public void AtTheLimit_NothingIsDropped()
    {
        var remembered = Remembered(fresh: 1, expired: Limit - 1);

        DropExpired(remembered);

        Assert.Equal(Limit, remembered.Count);
    }

    [Fact]
    public void OverTheLimit_OnlyExpiredEntriesAreDropped()
    {
        var remembered = Remembered(fresh: 3, expired: Limit);

        DropExpired(remembered);

        Assert.Equal(3, remembered.Count);
        Assert.All(remembered.Keys, key => Assert.StartsWith("fresh-", key, StringComparison.Ordinal));
    }

    [Fact]
    public void OverTheLimitWithNothingExpired_EverythingIsDropped()
    {
        var remembered = Remembered(fresh: Limit + 1, expired: 0);

        DropExpired(remembered);

        Assert.Empty(remembered);
    }
}
