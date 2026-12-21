// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Infrastructure.Caching;

[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Query)]
public sealed class MemoryResponseCacheStampedeRaceTests
{
    [UnitTest]
    public async Task GetOrCreateAsync_ConcurrentMissesAcrossGateRemoval_NeverRunsFactoryConcurrently()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        using var cache = new MemoryResponseCache(memoryCache, NullLogger<MemoryResponseCache>.Instance);
        var violations = 0;

        for (var round = 0; round < 200; round++)
        {
            var key = $"race-key-{round}";
            var inFlight = 0;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var tasks = Enumerable.Range(0, 6).Select(async _ =>
            {
                await start.Task.ConfigureAwait(false);
                await cache.GetOrCreateAsync(
                    key,
                    async () =>
                    {
                        var active = Interlocked.Increment(ref inFlight);
                        if (active > 1)
                        {
                            Interlocked.Increment(ref violations);
                        }

                        await Task.Yield();
                        Interlocked.Decrement(ref inFlight);
                        return "value";
                    },
                    TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            }).ToArray();

            start.SetResult();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        Assert.Equal(0, violations);
    }

    [UnitTest]
    public async Task Dispose_WhileFactoryIsInFlight_DoesNotThrowObjectDisposedException()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var cache = new MemoryResponseCache(memoryCache, NullLogger<MemoryResponseCache>.Instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var waiter = Task.Run(() => cache.GetOrCreateAsync(
            "inflight-key",
            async () =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return "value";
            },
            TimeSpan.FromMinutes(1)));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cache.Dispose();
        release.SetResult();

        var exception = await Record.ExceptionAsync(() => waiter);
        Assert.Null(exception);
    }
}
