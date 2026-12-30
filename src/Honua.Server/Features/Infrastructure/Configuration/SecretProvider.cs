// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Configuration;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Configuration;

internal sealed class SecretProvider : ISecretProvider, IDisposable
{
    private readonly IConnectionSecretResolver _secretResolver;
    private readonly SecretProviderOptions _options;
    private readonly ILogger<SecretProvider> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly Timer? _cacheCleanupTimer;
    private bool _disposed;

    public SecretProvider(
        IConnectionSecretResolver secretResolver,
        IOptions<SecretProviderOptions> options,
        ILogger<SecretProvider> logger,
        TimeProvider? timeProvider = null)
    {
        _secretResolver = secretResolver ?? throw new ArgumentNullException(nameof(secretResolver));
        _options = options.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (_options.EnableCaching)
        {
            // Run cache cleanup every hour
            _cacheCleanupTimer = new Timer(CleanupExpiredEntries, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        }
    }

    public string ProviderName => "CompositeSecretProvider";

    public bool CanProvideSecret(string secretKey) => IsSecretReference(secretKey);

    public async Task<string?> GetSecretAsync(string secretRef, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretRef);

        if (_options.LogSecretAccess)
        {
            var maskedSecretRef = MaskSecretReference(secretRef);
            SecretProviderLog.AttemptingSecretRetrieval(_logger, maskedSecretRef);
        }

        // Check cache first
        if (_options.EnableCaching && TryGetFromCache(secretRef, out var cachedValue))
        {
            var maskedSecretRef = MaskSecretReference(secretRef);
            SecretProviderLog.SecretRetrievedFromCache(_logger, maskedSecretRef);
            return cachedValue;
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(_options.OperationTimeout);
            using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            var value = await _secretResolver.ResolveConnectionStringAsync(secretRef, combinedCts.Token)
                .ConfigureAwait(false);

            if (_options.EnableCaching && !string.IsNullOrEmpty(value))
            {
                await CacheSecretAsync(secretRef, value).ConfigureAwait(false);
            }

            var maskedSecretRef = MaskSecretReference(secretRef);
            SecretProviderLog.SecretRetrieved(_logger, maskedSecretRef);
            return value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var maskedSecretRef = MaskSecretReference(secretRef);
            var failure = ex is OperationCanceledException
                ? new TimeoutException($"Secret retrieval timed out after {_options.OperationTimeout}.", ex)
                : ex;
            SecretProviderLog.SecretRetrievalFailed(_logger, maskedSecretRef, failure);
            throw new SecretNotFoundException(secretRef, $"Failed to retrieve secret: {failure.Message}", failure);
        }
    }

    public async Task<string?> GetSecretOrDefaultAsync(string secretRef, string? defaultValue = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetSecretAsync(secretRef, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretNotFoundException)
        {
            var maskedSecretRef = MaskSecretReference(secretRef);
            SecretProviderLog.SecretNotFoundUsingDefault(_logger, maskedSecretRef);
            return defaultValue;
        }
    }

    public async Task<bool> CanResolveSecretAsync(string secretRef, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            return false;
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(_options.OperationTimeout);
            using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            return await _secretResolver.CanResolveSecretAsync(secretRef, combinedCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var maskedSecretRef = MaskSecretReference(secretRef);
            var failure = ex is OperationCanceledException
                ? new TimeoutException($"Secret resolution check timed out after {_options.OperationTimeout}.", ex)
                : ex;
            SecretProviderLog.SecretResolutionTestFailed(_logger, maskedSecretRef, failure);
            return false;
        }
    }

    public string[] GetSupportedProviders() => _secretResolver.GetSupportedProviders();

    public bool IsSecretReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var colonIndex = value.IndexOf(':', StringComparison.Ordinal);
        if (colonIndex <= 0)
        {
            return false;
        }

        var prefix = value[..colonIndex];
        return GetSupportedProviders().Contains(prefix, StringComparer.OrdinalIgnoreCase);
    }

    private bool TryGetFromCache(string secretRef, out string? value)
    {
        value = null;

        if (!_cache.TryGetValue(secretRef, out var entry))
        {
            return false;
        }

        if (entry.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            // Remove expired entry
            _cache.TryRemove(secretRef, out _);
            return false;
        }

        value = entry.Value;
        return true;
    }

    private async Task CacheSecretAsync(string secretRef, string value)
    {
        // Enforce cache size limit
        if (_cache.Count >= _options.MaxCacheSize)
        {
            await _cacheLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_cache.Count >= _options.MaxCacheSize)
                {
                    // Remove oldest entries (simple LRU approximation)
                    var toRemove = _cache
                        .OrderBy(kvp => kvp.Value.CreatedAt)
                        .Take(_cache.Count - _options.MaxCacheSize + 1)
                        .Select(kvp => kvp.Key)
                        .ToList();

                    foreach (var key in toRemove)
                    {
                        _cache.TryRemove(key, out _);
                    }
                }
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        var now = _timeProvider.GetUtcNow();
        var entry = new CacheEntry(value, now, now.Add(_options.CacheDuration));
        _cache[secretRef] = entry;
    }

    private void CleanupExpiredEntries(object? state)
    {
        if (_disposed)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var expiredKeys = _cache
            .Where(kvp => kvp.Value.ExpiresAt <= now)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in expiredKeys)
        {
            _cache.TryRemove(key, out _);
        }

        if (expiredKeys.Count > 0)
        {
            SecretProviderLog.ExpiredSecretCacheEntriesCleanedUp(_logger, expiredKeys.Count);
        }
    }

    private static string MaskSecretReference(string secretRef)
    {
        var colonIndex = secretRef.IndexOf(':', StringComparison.Ordinal);
        if (colonIndex <= 0)
        {
            return "***";
        }

        var prefix = secretRef[..colonIndex];
        return $"{prefix}:***";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _cacheCleanupTimer?.Dispose();
        _cacheLock.Dispose();
        _disposed = true;
    }

    private sealed record CacheEntry(string Value, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);
}
