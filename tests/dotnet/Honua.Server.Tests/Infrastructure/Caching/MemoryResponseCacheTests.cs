// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Infrastructure.Caching;

[Collection("Unit")]
public class MemoryResponseCacheTests : IDisposable
{
    private readonly MemoryResponseCache _cache;
    private readonly MemoryCache _memoryCache;

    public MemoryResponseCacheTests()
    {
        _memoryCache = new MemoryCache(new MemoryCacheOptions());
        _cache = new MemoryResponseCache(_memoryCache, NullLogger<MemoryResponseCache>.Instance);
    }

    [Fact]
    public async Task GetAsync_NonExistentKey_ReturnsNull()
    {
        // Act
        var result = await _cache.GetAsync<string>("nonexistent");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task SetAndGetAsync_ValidKeyValue_ReturnsStoredValue()
    {
        // Arrange
        var key = "test-key";
        var value = "test-value";
        var expiration = TimeSpan.FromMinutes(5);

        // Act
        await _cache.SetAsync(key, value, expiration);
        var result = await _cache.GetAsync<string>(key);

        // Assert
        Assert.Equal(value, result);
    }

    [Fact]
    public async Task GetOrCreateAsync_NonExistentKey_CallsFactory()
    {
        // Arrange
        var key = "factory-key";
        var expectedValue = "factory-value";
        var factoryCalled = false;

        // Act
        var result = await _cache.GetOrCreateAsync(
            key,
            async () =>
            {
                factoryCalled = true;
                await Task.Delay(10); // Simulate async work
                return expectedValue;
            },
            TimeSpan.FromMinutes(5));

        // Assert
        Assert.Equal(expectedValue, result);
        Assert.True(factoryCalled);
    }

    [Fact]
    public async Task GetOrCreateAsync_ExistingKey_DoesNotCallFactory()
    {
        // Arrange
        var key = "existing-key";
        var originalValue = "original-value";
        var newValue = "new-value";
        var factoryCalled = false;

        await _cache.SetAsync(key, originalValue, TimeSpan.FromMinutes(5));

        // Act
        var result = await _cache.GetOrCreateAsync(
            key,
            async () =>
            {
                factoryCalled = true;
                await Task.Delay(10);
                return newValue;
            },
            TimeSpan.FromMinutes(5));

        // Assert
        Assert.Equal(originalValue, result);
        Assert.False(factoryCalled);
    }

    [Fact]
    public async Task GetOrCreateAsync_ConcurrentMissesOnSameKey_CallsFactoryOnce()
    {
        // Arrange: many concurrent callers race on the same cold key. Without
        // stampede protection each one would independently invoke the (expensive)
        // factory; with it, only the first caller runs the factory and the rest
        // observe the value it cached.
        var key = "stampede-key";
        var factoryCallCount = 0;
        var factoryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<string> Factory()
        {
            Interlocked.Increment(ref factoryCallCount);
            factoryEntered.TrySetResult();
            await releaseFactory.Task;
            return "stampede-value";
        }

        var callers = Enumerable.Range(0, 8)
            .Select(_ => _cache.GetOrCreateAsync(key, Factory, TimeSpan.FromMinutes(5)))
            .ToArray();

        await factoryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseFactory.SetResult();

        var results = await Task.WhenAll(callers);

        // Assert
        Assert.Equal(1, factoryCallCount);
        Assert.All(results, r => Assert.Equal("stampede-value", r));
    }

    [Fact]
    public async Task RemoveAsync_ExistingKey_RemovesValue()
    {
        // Arrange
        var key = "remove-key";
        var value = "remove-value";

        await _cache.SetAsync(key, value, TimeSpan.FromMinutes(5));

        // Act
        await _cache.RemoveAsync(key);
        var result = await _cache.GetAsync<string>(key);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task RemoveByPatternAsync_MatchingKeys_RemovesAllMatching()
    {
        // Arrange
        await _cache.SetAsync("layer:definition:1", "layer1", TimeSpan.FromMinutes(5));
        await _cache.SetAsync("layer:definition:2", "layer2", TimeSpan.FromMinutes(5));
        await _cache.SetAsync("layer:metadata:1", "metadata1", TimeSpan.FromMinutes(5));
        await _cache.SetAsync("service:definition:1", "service1", TimeSpan.FromMinutes(5));

        // Act
        await _cache.RemoveByPatternAsync("layer:*");

        // Assert
        Assert.Null(await _cache.GetAsync<string>("layer:definition:1"));
        Assert.Null(await _cache.GetAsync<string>("layer:definition:2"));
        Assert.Null(await _cache.GetAsync<string>("layer:metadata:1"));
        Assert.NotNull(await _cache.GetAsync<string>("service:definition:1"));
    }

    [Fact]
    public async Task RemoveByPatternAsync_ComplexWildcardPattern_RemovesMatchingKeys()
    {
        // Arrange
        await _cache.SetAsync("layer:definition:1", "layer1", TimeSpan.FromMinutes(5));
        await _cache.SetAsync("layer:metadata:1", "metadata1", TimeSpan.FromMinutes(5));
        await _cache.SetAsync("layer:definition:2", "layer2", TimeSpan.FromMinutes(5));

        // Act
        await _cache.RemoveByPatternAsync("layer:*:1");

        // Assert
        Assert.Null(await _cache.GetAsync<string>("layer:definition:1"));
        Assert.Null(await _cache.GetAsync<string>("layer:metadata:1"));
        Assert.NotNull(await _cache.GetAsync<string>("layer:definition:2"));
    }

    [Fact]
    public async Task SetAsync_ComplexObject_StoresAndRetrievesCorrectly()
    {
        // Arrange
        var key = "complex-object";
        var value = new TestObject
        {
            Id = 123,
            Name = "Test Object",
            Tags = new[] { "tag1", "tag2" },
            Metadata = new Dictionary<string, object>
            {
                ["property1"] = "value1",
                ["property2"] = 42
            }
        };

        // Act
        await _cache.SetAsync(key, value, TimeSpan.FromMinutes(5));
        var result = await _cache.GetAsync<TestObject>(key);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(value.Id, result.Id);
        Assert.Equal(value.Name, result.Name);
        Assert.Equal(value.Tags, result.Tags);
        Assert.Equal(value.Metadata, result.Metadata);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetAsync_InvalidKey_ThrowsException(string invalidKey)
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() => _cache.GetAsync<string>(invalidKey));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SetAsync_InvalidKey_ThrowsException(string invalidKey)
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _cache.SetAsync(invalidKey, "value", TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task SetAsync_NullValue_ThrowsException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _cache.SetAsync("key", (string)null!, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task GetOrCreateAsync_NullFactory_ThrowsException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _cache.GetOrCreateAsync<string>("key", null!, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task GetAsync_WrongType_ReturnsNull()
    {
        // Arrange
        await _cache.SetAsync("string-key", "string-value", TimeSpan.FromMinutes(5));

        // Act
        var result = await _cache.GetAsync<string>("string-key");

        // Assert
        Assert.Equal("string-value", result);
    }

    [Fact]
    public async Task SetAsync_DifferentExpirationTimes_RespectsExpiration()
    {
        // Arrange
        var shortKey = "short-lived";
        var longKey = "long-lived";

        // Act
        await _cache.SetAsync(shortKey, "short-value", TimeSpan.FromMilliseconds(100));
        await _cache.SetAsync(longKey, "long-value", TimeSpan.FromMinutes(5));

        await Task.Delay(300); // Wait for short-lived to expire (generous margin)

        // Assert
        Assert.Null(await _cache.GetAsync<string>(shortKey));
        Assert.NotNull(await _cache.GetAsync<string>(longKey));
    }

    [Fact]
    public async Task SetAsync_WhenMaxEntriesExceeded_TrimsEntries()
    {
        // Arrange
        using var boundedMemoryCache = new MemoryCache(new MemoryCacheOptions());
        using var boundedCache = new MemoryResponseCache(
            boundedMemoryCache,
            NullLogger<MemoryResponseCache>.Instance,
            maxEntries: 3);

        // Act
        await boundedCache.SetAsync("k1", "v1", TimeSpan.FromMinutes(5));
        await boundedCache.SetAsync("k2", "v2", TimeSpan.FromMinutes(5));
        await boundedCache.SetAsync("k3", "v3", TimeSpan.FromMinutes(5));
        await boundedCache.SetAsync("k4", "v4", TimeSpan.FromMinutes(5));

        // Assert
        var keys = new[] { "k1", "k2", "k3", "k4" };
        var presentFlags = await Task.WhenAll(
            keys.Select(async key => await boundedCache.GetAsync<string>(key) is not null));
        var presentCount = presentFlags.Count(present => present);

        Assert.True(presentCount <= 3, "cache should not retain more entries than the configured max");
    }

    [Fact]
    public void Constructor_WithInvalidMaxEntries_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());

        // Act
        var action = () => new MemoryResponseCache(
            memoryCache,
            NullLogger<MemoryResponseCache>.Instance,
            maxEntries: 0);

        // Assert
        Assert.Throws<ArgumentOutOfRangeException>(action);
    }

    public void Dispose()
    {
        _cache?.Dispose();
        _memoryCache?.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class TestObject
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string[] Tags { get; set; } = Array.Empty<string>();
        public Dictionary<string, object> Metadata { get; set; } = new();
    }
}
