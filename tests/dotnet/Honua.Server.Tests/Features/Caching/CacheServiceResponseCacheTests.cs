// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Caching;

[Protocol(TestProtocols.TestQuality)]
public sealed class CacheServiceResponseCacheTests
{
    [Theory]
    [MemberData(nameof(GetNamespaceCases))]
    public async Task SetAsync_And_RemoveByPatternAsync_UseResponseNamespaceVersions(CacheNamespaceCase testCase)
    {
        var setCache = new RecordingCacheService(testCase.VersionValues);
        var responseCache = new CacheServiceResponseCache(setCache);

        await responseCache.SetAsync(testCase.CacheKey, "payload", TimeSpan.FromMinutes(1));

        setCache.VersionLookups.Should().Equal(testCase.ExpectedVersionLookups);
        setCache.ValueWrites.Should().ContainSingle().Which.Should().Be(testCase.ExpectedStorageKey);
        setCache.ValueWrites.Single().Should().NotStartWith("response:response:");

        var invalidationCache = new RecordingCacheService();
        var invalidationResponseCache = new CacheServiceResponseCache(invalidationCache);

        await invalidationResponseCache.RemoveByPatternAsync(testCase.Pattern);

        invalidationCache.VersionWrites.Should().Equal(testCase.ExpectedVersionWrites);
        invalidationCache.PatternRemovals.Should().BeEmpty();
    }

    [UnitTest]
    public async Task RemoveByPatternAsync_GlobalQueryPatterns_BumpQueryNamespaces()
    {
        var cache = new RecordingCacheService();
        var responseCache = new CacheServiceResponseCache(cache);

        await responseCache.RemoveByPatternAsync(ResponseCacheUtilities.BuildFeatureServerPattern());
        await responseCache.RemoveByPatternAsync(ResponseCacheUtilities.BuildOgcPattern());
        await responseCache.RemoveByPatternAsync(ResponseCacheUtilities.BuildODataPattern());

        cache.VersionWrites.Should().BeEquivalentTo(
        [
            "response-version:query:featureserver",
            "response-version:query:ogc",
            "response-version:query:odata"
        ]);
        cache.PatternRemovals.Should().BeEmpty();
    }

    [UnitTest]
    public async Task SetAsync_CachedResponseOverEntryCap_IsNotStored()
    {
        var cache = new RecordingCacheService();
        var responseCache = new CacheServiceResponseCache(cache, new CacheOptions
        {
            ResponseCacheMaxEntryBytes = 1024,
            ResponseCacheMaxBytes = 8192
        });

        await responseCache.SetAsync(
            "response:query:featureserver:service:alpha:layer:1:over",
            new CachedResponse(new byte[2048], "application/json"),
            TimeSpan.FromMinutes(1));

        cache.ValueWrites.Should().BeEmpty();
    }

    [UnitTest]
    public async Task SetAsync_CachedResponseOverByteBudget_IsNotStoredUntilReleased()
    {
        var cache = new RecordingCacheService();
        var responseCache = new CacheServiceResponseCache(cache, new CacheOptions
        {
            ResponseCacheMaxEntryBytes = 1000,
            ResponseCacheMaxBytes = 1500
        });
        var payload = new CachedResponse(new byte[1000], "application/json");
        const string firstKey = "response:query:featureserver:service:alpha:layer:1:one";
        const string secondKey = "response:query:featureserver:service:alpha:layer:1:two";

        await responseCache.SetAsync(firstKey, payload, TimeSpan.FromMinutes(5));
        await responseCache.SetAsync(secondKey, payload, TimeSpan.FromMinutes(5));
        cache.ValueWrites.Should().ContainSingle();

        await responseCache.RemoveAsync(firstKey);
        await responseCache.SetAsync(secondKey, payload, TimeSpan.FromMinutes(5));
        cache.ValueWrites.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task SetAsync_BackingCacheFailure_ReleasesReservationSoRecoveryWriteSucceeds()
    {
        var cache = new RecordingCacheService { FailNextSet = true };
        var responseCache = new CacheServiceResponseCache(cache, new CacheOptions
        {
            ResponseCacheMaxEntryBytes = 1000,
            ResponseCacheMaxBytes = 1500
        });
        var payload = new CachedResponse(new byte[1000], "application/json");
        const string failedKey = "response:query:featureserver:service:alpha:layer:1:outage";
        const string recoveryKey = "response:query:featureserver:service:alpha:layer:1:recovery";

        var act = () => responseCache.SetAsync(failedKey, payload, TimeSpan.FromMinutes(5));
        await act.Should().ThrowAsync<InvalidOperationException>();
        cache.ValueWrites.Should().BeEmpty();

        cache.FailNextSet = false;
        await responseCache.SetAsync(recoveryKey, payload, TimeSpan.FromMinutes(5));
        cache.ValueWrites.Should().ContainSingle();
    }

    [UnitTest]
    public async Task SetAsync_ExpiredReservation_DoesNotCountAgainstTheBudget()
    {
        var cache = new RecordingCacheService();
        var responseCache = new CacheServiceResponseCache(cache, new CacheOptions
        {
            ResponseCacheMaxEntryBytes = 1000,
            ResponseCacheMaxBytes = 1500
        });
        var payload = new CachedResponse(new byte[1000], "application/json");

        await responseCache.SetAsync(
            "response:query:featureserver:service:alpha:layer:1:expired",
            payload,
            TimeSpan.FromTicks(-1));
        await responseCache.SetAsync(
            "response:query:featureserver:service:alpha:layer:1:fresh",
            payload,
            TimeSpan.FromMinutes(5));

        cache.ValueWrites.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task SetAsync_ReplacingTheSameKey_FitsInTheBudget()
    {
        var cache = new RecordingCacheService();
        var responseCache = new CacheServiceResponseCache(cache, new CacheOptions
        {
            ResponseCacheMaxEntryBytes = 1000,
            ResponseCacheMaxBytes = 1500
        });
        var payload = new CachedResponse(new byte[1000], "application/json");
        const string key = "response:query:featureserver:service:alpha:layer:1:same";

        await responseCache.SetAsync(key, payload, TimeSpan.FromMinutes(5));
        await responseCache.SetAsync(key, payload, TimeSpan.FromMinutes(5));

        cache.ValueWrites.Should().HaveCount(2);
    }

    public static IEnumerable<object[]> GetNamespaceCases()
    {
        yield return [
            new CacheNamespaceCase(
                Name: "feature-server",
                CacheKey: "response:query:featureserver:service:alpha:layer:7:abc123",
                Pattern: "response:query:featureserver:service:alpha:layer:7:*",
                VersionValues: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["response-version:query:featureserver"] = "g",
                    ["response-version:query:featureserver:layer:7"] = "l7",
                    ["response-version:query:featureserver:service:alpha"] = "sa",
                    ["response-version:query:featureserver:service:alpha:layer:7"] = "sal7"
                },
                ExpectedStorageKey: "response:query:featureserver:service:alpha:layer:7:abc123:v:g:l7:sa:sal7",
                ExpectedVersionLookups: [
                    "response-version:query:featureserver",
                    "response-version:query:featureserver:layer:7",
                    "response-version:query:featureserver:service:alpha",
                    "response-version:query:featureserver:service:alpha:layer:7"
                ],
                ExpectedVersionWrites: [
                    "response-version:query:featureserver:service:alpha:layer:7"
                ])];

        yield return [
            new CacheNamespaceCase(
                Name: "ogc",
                CacheKey: "response:query:ogc:collection:roads:abc123",
                Pattern: "response:query:ogc:collection:roads:*",
                VersionValues: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["response-version:query:ogc"] = "g",
                    ["response-version:query:ogc:collection:roads"] = "c1"
                },
                ExpectedStorageKey: "response:query:ogc:collection:roads:abc123:v:g:c1",
                ExpectedVersionLookups: [
                    "response-version:query:ogc",
                    "response-version:query:ogc:collection:roads"
                ],
                ExpectedVersionWrites: [
                    "response-version:query:ogc:collection:roads"
                ])];

        yield return [
            new CacheNamespaceCase(
                Name: "odata",
                CacheKey: "response:query:odata:layer:42:abc123",
                Pattern: "response:query:odata:layer:42:*",
                VersionValues: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["response-version:query:odata"] = "g",
                    ["response-version:query:odata:layer:42"] = "l42"
                },
                ExpectedStorageKey: "response:query:odata:layer:42:abc123:v:g:l42",
                ExpectedVersionLookups: [
                    "response-version:query:odata",
                    "response-version:query:odata:layer:42"
                ],
                ExpectedVersionWrites: [
                    "response-version:query:odata:layer:42"
                ])];

    }

    public sealed record CacheNamespaceCase(
        string Name,
        string CacheKey,
        string Pattern,
        IReadOnlyDictionary<string, string> VersionValues,
        string ExpectedStorageKey,
        string[] ExpectedVersionLookups,
        string[] ExpectedVersionWrites);

    private sealed class RecordingCacheService : ICacheService
    {
        private readonly Dictionary<string, string> _versionValues;

        public RecordingCacheService(IReadOnlyDictionary<string, string>? versionValues = null)
        {
            _versionValues = versionValues is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(versionValues, StringComparer.Ordinal);
        }

        public List<string> VersionLookups { get; } = [];
        public List<string> VersionWrites { get; } = [];
        public List<string> ValueWrites { get; } = [];
        public List<string> RemovedKeys { get; } = [];
        public List<string> PatternRemovals { get; } = [];
        public bool FailNextSet { get; set; }

        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
        {
            if (_versionValues.TryGetValue(key, out var version))
            {
                VersionLookups.Add(key);
                if (typeof(T) == typeof(string))
                {
                    return Task.FromResult<T?>((T?)(object?)version);
                }
            }

            return Task.FromResult<T?>(null);
        }

        public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class
            => SetAsync(key, value, TimeSpan.FromMinutes(1), cancellationToken);

        public Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken = default) where T : class
        {
            if (FailNextSet && !key.StartsWith("response-version:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Simulated backing cache outage.");
            }

            if (key.StartsWith("response-version:", StringComparison.Ordinal))
            {
                VersionWrites.Add(key);
                _versionValues[key] = value is string stringValue ? stringValue : value?.ToString() ?? string.Empty;
            }
            else
            {
                ValueWrites.Add(key);
            }

            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            RemovedKeys.Add(key);
            return Task.CompletedTask;
        }

        public Task RemoveByPatternAsync(string pattern, CancellationToken cancellationToken = default)
        {
            PatternRemovals.Add(pattern);
            return Task.CompletedTask;
        }

        public Task<T?> GetOrSetAsync<T>(string key, Func<CancellationToken, Task<T?>> factory, CancellationToken cancellationToken = default) where T : class
            => GetOrSetAsync(key, factory, TimeSpan.FromMinutes(1), cancellationToken);

        public async Task<T?> GetOrSetAsync<T>(
            string key,
            Func<CancellationToken, Task<T?>> factory,
            TimeSpan ttl,
            CancellationToken cancellationToken = default) where T : class
        {
            var value = await GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
            if (value != null)
            {
                return value;
            }

            value = await factory(cancellationToken).ConfigureAwait(false);
            if (value != null)
            {
                await SetAsync(key, value, ttl, cancellationToken).ConfigureAwait(false);
            }

            return value;
        }

        public Task<CacheEntryMetadata<T>> GetWithMetadataAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
            => Task.FromResult(CacheEntryMetadata<T>.Miss());
    }
}
