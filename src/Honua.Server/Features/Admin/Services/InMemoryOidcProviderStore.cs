// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin.Services;

internal sealed class InMemoryOidcProviderStore : IOidcProviderStore
{
    private readonly ConcurrentDictionary<Guid, OidcProviderConfiguration> _providers = new();
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly OidcRuntimeProviderRegistry? _registry;
    private readonly ILogger<InMemoryOidcProviderStore>? _logger;

    public InMemoryOidcProviderStore(
        IHttpClientFactory? httpClientFactory = null,
        OidcRuntimeProviderRegistry? registry = null,
        ILogger<InMemoryOidcProviderStore>? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _registry = registry;
        _logger = logger;
    }

    public Task<IReadOnlyList<OidcProviderConfiguration>> ListProvidersAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<OidcProviderConfiguration> result = _providers.Values.ToList().AsReadOnly();
        return Task.FromResult(result);
    }

    public Task<OidcProviderConfiguration?> GetProviderAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        _providers.TryGetValue(providerId, out var provider);
        return Task.FromResult(provider);
    }

    public Task<OidcProviderConfiguration> CreateProviderAsync(OidcProviderConfiguration provider, CancellationToken cancellationToken = default)
    {
        if (!_providers.TryAdd(provider.ProviderId, provider))
        {
            throw new InvalidOperationException($"Provider with ID '{provider.ProviderId}' already exists.");
        }

        Publish();
        return Task.FromResult(provider);
    }

    public Task<OidcProviderConfiguration?> UpdateProviderAsync(Guid providerId, Func<OidcProviderConfiguration, OidcProviderConfiguration> update, CancellationToken cancellationToken = default)
    {
        while (_providers.TryGetValue(providerId, out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var updated = update(current);
            if (_providers.TryUpdate(providerId, updated, current))
            {
                Publish();
                return Task.FromResult<OidcProviderConfiguration?>(updated);
            }
        }
        return Task.FromResult<OidcProviderConfiguration?>(null);
    }

    public Task<bool> DeleteProviderAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        var removed = _providers.TryRemove(providerId, out _);
        if (removed)
        {
            Publish();
        }

        return Task.FromResult(removed);
    }

    public async Task<OidcProviderTestResult> TestProviderAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        _providers.TryGetValue(providerId, out var provider);
        var result = await OidcProviderDiscoveryProbe.TestAsync(
            provider, new OidcDiscoveryProbeContext(_httpClientFactory, _logger), cancellationToken).ConfigureAwait(false);
        RecordTestResult(providerId, result, cancellationToken);
        return result;
    }

    private void RecordTestResult(Guid providerId, OidcProviderTestResult result, CancellationToken cancellationToken)
    {
        while (_providers.TryGetValue(providerId, out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var updated = PostgresOidcProviderStore.WithTestResult(current, result);
            if (_providers.TryUpdate(providerId, updated, current))
            {
                return;
            }
        }
    }

    private void Publish()
    {
        if (_registry is null)
        {
            return;
        }

        var published = _providers.Values
            .Select(provider => new OidcRuntimeProvider(
                provider.ProviderId.ToString("D"),
                provider.ProviderType,
                provider.Name,
                provider.Authority,
                provider.ClientId,
                provider.Enabled,
                provider.ClientSecret))
            .ToArray();
        _registry.Replace(published);
    }

}
