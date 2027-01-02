// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed class PostgresOidcProviderStore(PostgresConfigurationDocuments documents, IHttpClientFactory? httpClientFactory = null) : IOidcProviderStore
{
    internal const string DocumentKind = "oidc-provider";

    private static readonly ConfigurationCollection<OidcProviderConfiguration> Collection =
        new(DocumentKind, SharedConfigurationJsonContext.Default.OidcProviderConfiguration);
    private readonly ConfigurationCollectionStore<OidcProviderConfiguration> _store = new(documents, Collection);
    private readonly ConcurrentDictionary<Guid, OidcProviderTestResult> _lastTestResults = new();

    public async Task<IReadOnlyList<OidcProviderConfiguration>> ListProvidersAsync(CancellationToken cancellationToken = default)
        => (await _store.ReadAsync(cancellationToken).ConfigureAwait(false)).Documents
            .Select(document => ApplyLastTestResult(document.Value))
            .ToArray();

    internal Task<int> CountConfiguredProvidersAsync(CancellationToken cancellationToken = default)
        => documents.CountAsync(DocumentKind, cancellationToken);

    public async Task<OidcProviderConfiguration?> GetProviderAsync(Guid providerId, CancellationToken cancellationToken = default)
        => (await ListProvidersAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(provider => provider.ProviderId == providerId);

    public Task<OidcProviderConfiguration> CreateProviderAsync(OidcProviderConfiguration provider, CancellationToken cancellationToken = default)
        => _store.CreateAsync(provider.ProviderId.ToString("D"), provider, cancellationToken);

    internal async Task<OidcProviderConfiguration?> CreateProviderIfBelowLimitAsync(
        OidcProviderConfiguration provider, int maximumProviders, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumProviders);
        var write = documents.PrepareWrite(Collection, new(provider.ProviderId.ToString("D"), 0, provider));
        for (var attempt = 0; attempt < ConfigurationWriteContention.MaxAttempts; attempt++)
        {
            var snapshot = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot.Documents.Count >= maximumProviders)
            {
                return null;
            }
            if (await documents.WriteBatchAsync(snapshot.Generation, [write], cancellationToken).ConfigureAwait(false))
            {
                return provider;
            }
            await ConfigurationWriteContention.PauseAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
        throw new ConfigurationWriteConflictException();
    }

    public async Task<OidcProviderConfiguration?> UpdateProviderAsync(Guid providerId, Func<OidcProviderConfiguration, OidcProviderConfiguration> update, CancellationToken cancellationToken = default)
    {
        var updated = await _store.MutateAsync(providerId.ToString("D"), current => current is null ? null : update(current), cancellationToken).ConfigureAwait(false);
        if (updated is not null)
        {
            _lastTestResults.TryRemove(providerId, out _);
        }

        return updated;
    }

    public async Task<bool> DeleteProviderAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        var deleted = await _store.DeleteAsync(providerId.ToString("D"), cancellationToken).ConfigureAwait(false);
        _lastTestResults.TryRemove(providerId, out _);
        return deleted;
    }

    public async Task<OidcProviderTestResult> TestProviderAsync(Guid providerId, CancellationToken cancellationToken = default)
    {
        var result = await OidcProviderDiscoveryProbe.TestAsync(await GetProviderAsync(providerId, cancellationToken).ConfigureAwait(false),
            httpClientFactory, cancellationToken).ConfigureAwait(false);
        // Keep probe outcomes outside configuration_documents so testing neither adds a revision
        // (which would block Undo on the previous edit) nor bumps configuration_generation.
        _lastTestResults[providerId] = result;
        return result;
    }

    private OidcProviderConfiguration ApplyLastTestResult(OidcProviderConfiguration provider)
        => _lastTestResults.TryGetValue(provider.ProviderId, out var result)
            ? WithTestResult(provider, result)
            : provider;

    internal static OidcProviderConfiguration WithTestResult(OidcProviderConfiguration current, OidcProviderTestResult result) => new()
    {
        ProviderId = current.ProviderId,
        Name = current.Name,
        ProviderType = current.ProviderType,
        Authority = current.Authority,
        ClientId = current.ClientId,
        ClientSecret = current.ClientSecret,
        Enabled = current.Enabled,
        IsHealthy = result.IsReachable,
        CreatedAt = current.CreatedAt,
        UpdatedAt = current.UpdatedAt,
        LastHealthCheck = result.TestedAt,
    };
}
