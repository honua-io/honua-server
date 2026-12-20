// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Hosting.UnitTests.Source.Features.Caching;

public sealed class AuditWave21HostingTests
{
    [UnitTest]
    public async Task CacheServiceResponseCache_ConcurrentInvalidationDuringRead_DoesNotPoisonLocalVersionCache()
    {
        var backend = new DelayedVersionCache();
        var cache = new CacheServiceResponseCache(backend);
        const string key = "query:featureserver:service:alpha:layer:1:item";
        const string pattern = "query:featureserver:service:alpha:layer:1:*";
        var payload = new CachedResponse(Encoding.UTF8.GetBytes("{}"), "application/json", "etag");

        var readTask = cache.GetAsync<CachedResponse>(key);
        await backend.FirstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await cache.RemoveByPatternAsync(pattern);
        backend.ReleaseReads.SetResult();
        _ = await readTask;

        await cache.SetAsync(key, payload, TimeSpan.FromMinutes(5));
        var roundTripped = await cache.GetAsync<CachedResponse>(key);

        roundTripped.Should().NotBeNull();
    }

    private sealed class DelayedVersionCache : ICacheService
    {
        private readonly Dictionary<string, object> _store = new(StringComparer.Ordinal);
        private int _versionReads;

        public TaskCompletionSource FirstReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseReads { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsUsingFallback => false;
        public bool IsProcessLocal => false;

        public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
        {
            if (key.StartsWith("response-version:", StringComparison.Ordinal) &&
                Interlocked.Increment(ref _versionReads) <= 4)
            {
                var snapshot = _store.TryGetValue(key, out var existing) ? existing as T : null;
                FirstReadEntered.TrySetResult();
                await ReleaseReads.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return snapshot;
            }

            return _store.TryGetValue(key, out var value) ? value as T : null;
        }

        public Task<CacheEntryMetadata<T>> GetWithMetadataAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
            => Task.FromResult(CacheEntryMetadata<T>.Miss());

        public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class
            => SetAsync(key, value, TimeSpan.FromMinutes(5), cancellationToken);

        public Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken = default) where T : class
        {
            _store[key] = value;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }

        public Task RemoveByPatternAsync(string pattern, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<T?> GetOrSetAsync<T>(string key, Func<CancellationToken, Task<T?>> factory, CancellationToken cancellationToken = default) where T : class
            => factory(cancellationToken);

        public Task<T?> GetOrSetAsync<T>(string key, Func<CancellationToken, Task<T?>> factory, TimeSpan ttl, CancellationToken cancellationToken = default) where T : class
            => factory(cancellationToken);

        public Task<CacheStorageMetrics> GetStorageMetricsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new CacheStorageMetrics { Backend = "memory", IsUsingFallback = false, LocalKeyCount = _store.Count });
    }
}
