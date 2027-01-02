// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Spec.Domain;
using Honua.Core.Features.Spec.Services;

namespace Honua.Core.Tests.Features.Spec;

public class InMemoryContentHashArtifactCacheTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Put_ThenTryGet_ReturnsReference()
    {
        var cache = new InMemoryContentHashArtifactCache();
        var payload = new SpecArtifactPayload
        {
            ContentHash = "hash1",
            Bytes = new byte[] { 1, 2, 3 }
        };

        var put = await cache.PutAsync(payload);
        var got = await cache.TryGetAsync("hash1");

        Assert.NotNull(got);
        Assert.Equal("hash1", got!.ContentHash);
        Assert.Equal(3, got.Bytes);
        Assert.Equal("/v1/spec/artifact/hash1", got.Uri);
        Assert.Equal(put.ProducedAt, got.ProducedAt);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryGet_UnknownHash_ReturnsNull()
    {
        var cache = new InMemoryContentHashArtifactCache();

        var got = await cache.TryGetAsync("missing");

        Assert.Null(got);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task OpenRead_ReturnsStoredBytes()
    {
        var cache = new InMemoryContentHashArtifactCache();
        var bytes = new byte[] { 42, 43, 44, 45 };
        await cache.PutAsync(new SpecArtifactPayload { ContentHash = "hash2", Bytes = bytes });

        using var stream = await cache.OpenReadAsync("hash2");
        Assert.NotNull(stream);
        using var ms = new MemoryStream();
        await stream!.CopyToAsync(ms);
        Assert.Equal(bytes, ms.ToArray());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task PutWithTtl_ExpiresAfterAdvance()
    {
        var clock = new TestTimeProvider();
        var cache = new InMemoryContentHashArtifactCache(clock);

        await cache.PutAsync(new SpecArtifactPayload
        {
            ContentHash = "ephemeral",
            Bytes = new byte[] { 1 },
            Ttl = TimeSpan.FromSeconds(30)
        });

        var beforeExpiry = await cache.TryGetAsync("ephemeral");
        Assert.NotNull(beforeExpiry);

        clock.Advance(TimeSpan.FromSeconds(31));

        var afterExpiry = await cache.TryGetAsync("ephemeral");
        Assert.Null(afterExpiry);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Put_OverwritesEntryForSameHash()
    {
        var cache = new InMemoryContentHashArtifactCache();

        await cache.PutAsync(new SpecArtifactPayload { ContentHash = "h", Bytes = new byte[] { 1 } });
        await cache.PutAsync(new SpecArtifactPayload { ContentHash = "h", Bytes = new byte[] { 1, 2, 3, 4 } });

        var got = await cache.TryGetAsync("h");
        Assert.NotNull(got);
        Assert.Equal(4, got!.Bytes);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task PutAsync_SweepsPreviouslyExpiredEntries()
    {
        // PutAsync sweeps TTL-expired entries so write-only workloads with unique
        // mutable-source hashes reclaim memory without requiring reads.
        var clock = new TestTimeProvider();
        var cache = new InMemoryContentHashArtifactCache(clock);

        await cache.PutAsync(new SpecArtifactPayload
        {
            ContentHash = "ephemeral",
            Bytes = new byte[] { 1 },
            Ttl = TimeSpan.FromSeconds(30)
        });

        clock.Advance(TimeSpan.FromSeconds(31));

        // A subsequent Put on a completely different key must reclaim the
        // already-expired entry without requiring a read of the old hash.
        await cache.PutAsync(new SpecArtifactPayload
        {
            ContentHash = "fresh",
            Bytes = new byte[] { 2 }
        });

        Assert.False(cache.ContainsKey("ephemeral"));
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(1, cache.TotalBytes);

        var fresh = await cache.TryGetAsync("fresh");
        Assert.NotNull(fresh);

        var expired = await cache.TryGetAsync("ephemeral");
        Assert.Null(expired);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task PutAsync_PreservesNonExpiredTtlEntries()
    {
        // Guardrail: the sweep must only reclaim entries whose TTL has elapsed.
        // Entries that still have life remaining — including the one we just
        // wrote — survive unchanged.
        var clock = new TestTimeProvider();
        var cache = new InMemoryContentHashArtifactCache(clock);

        await cache.PutAsync(new SpecArtifactPayload
        {
            ContentHash = "still-alive",
            Bytes = new byte[] { 1 },
            Ttl = TimeSpan.FromMinutes(5)
        });

        clock.Advance(TimeSpan.FromMinutes(1));

        await cache.PutAsync(new SpecArtifactPayload
        {
            ContentHash = "fresh",
            Bytes = new byte[] { 2 }
        });

        Assert.NotNull(await cache.TryGetAsync("still-alive"));
        Assert.NotNull(await cache.TryGetAsync("fresh"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task PutAsync_ExceedsMaxEntries_EvictsDownToBudget()
    {
        // Budget eviction maintains an incremental byte total. Exercise its
        // bookkeeping across many distinct-key inserts.
        var cache = new InMemoryContentHashArtifactCache();
        const int overBudgetBy = 64;

        for (var i = 0; i < InMemoryContentHashArtifactCache.MaxEntries + overBudgetBy; i++)
        {
            await cache.PutAsync(new SpecArtifactPayload
            {
                ContentHash = $"entry-{i}",
                Bytes = new byte[] { 1 }
            });
        }

        var survivingCount = 0;
        for (var i = 0; i < InMemoryContentHashArtifactCache.MaxEntries + overBudgetBy; i++)
        {
            if (await cache.TryGetAsync($"entry-{i}") is not null)
            {
                survivingCount++;
            }
        }

        Assert.True(
            survivingCount <= InMemoryContentHashArtifactCache.MaxEntries,
            $"expected at most {InMemoryContentHashArtifactCache.MaxEntries} surviving entries, found {survivingCount}");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task PutAsync_OverwriteThenEvict_RunningByteTotalStaysConsistent()
    {
        const int budgetBytes = 4096;
        var cache = new InMemoryContentHashArtifactCache(timeProvider: null, maxEntries: 10, maxTotalBytes: budgetBytes);

        await cache.PutAsync(new SpecArtifactPayload { ContentHash = "grows", Bytes = new byte[16] });
        Assert.Equal(16, cache.TotalBytes);

        await cache.PutAsync(new SpecArtifactPayload { ContentHash = "grows", Bytes = new byte[budgetBytes] });
        Assert.Equal(budgetBytes, cache.TotalBytes);
        Assert.Equal(1, cache.EntryCount);
        Assert.True(cache.ContainsKey("grows"));

        await cache.PutAsync(new SpecArtifactPayload { ContentHash = "overflow", Bytes = new byte[16] });
        Assert.True(cache.TotalBytes <= budgetBytes);
        Assert.True(cache.EntryCount <= 1);
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 4, 18, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
