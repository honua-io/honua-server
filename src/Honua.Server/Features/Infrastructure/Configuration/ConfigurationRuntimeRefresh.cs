// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Identity.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Infrastructure.Configuration;

// The configuration_generation this task last observed. The background poller refreshes it every poll
// interval, so a read request takes it from memory. A write committed through this task, or an
// observation older than the stale bound, sends the next caller to Postgres first, so a task whose
// poll keeps failing confirms the configuration it serves on every request.
internal sealed class ConfigurationRuntimeRefresh(
    PostgresConfigurationDocuments documents,
    OidcRuntimeProviderRegistry registry,
    IOptions<ConfigurationGenerationOptions>? options = null) : IConfigurationGenerationRefresher, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _staleAfter = (options?.Value ?? new ConfigurationGenerationOptions()).EffectiveStaleAfter();
    private long _generation = -1;
    private long _observedLocalWrites = -1;
    private long _observedAt;
    private Action<IReadOnlyList<ClientCertificateTrustProfile>>? _onClientCertificateTrustRefreshed;

    internal void RegisterClientCertificateTrustSnapshot(
        Action<IReadOnlyList<ClientCertificateTrustProfile>> onRefreshed)
        => Volatile.Write(ref _onClientCertificateTrustRefreshed, onRefreshed);

    public long? ObservedGeneration
    {
        get
        {
            var current = Interlocked.Read(ref _generation);
            return current >= 0 ? current : null;
        }
    }

    public Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken)
        => TrustedObservation() is { } generation ? Task.FromResult(generation) : RefreshAsync(cancellationToken);

    public async Task<long> RefreshAsync(CancellationToken cancellationToken)
    {
        var localWrites = documents.CommittedWrites;
        var generation = await documents.GetGenerationAsync(cancellationToken).ConfigureAwait(false);
        if (generation == Interlocked.Read(ref _generation))
        {
            MarkObserved(localWrites);
            return generation;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReloadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task IConfigurationGenerationRefresher.RefreshAsync(CancellationToken cancellationToken)
        => _ = await RefreshAsync(cancellationToken).ConfigureAwait(false);

    private long? TrustedObservation()
    {
        var generation = Interlocked.Read(ref _generation);
        var trusted = generation >= 0
            && documents.CommittedWrites == Interlocked.Read(ref _observedLocalWrites)
            && TimeProvider.System.GetElapsedTime(Interlocked.Read(ref _observedAt)) <= _staleAfter;
        return trusted ? generation : null;
    }

    private async Task<long> ReloadAsync(CancellationToken cancellationToken)
    {
        var localWrites = documents.CommittedWrites;
        // Every request waits for this reload, so one unreadable provider must not refuse them all.
        var snapshot = await documents.ReadReadableAsync(new ConfigurationCollection<OidcProviderConfiguration>(
            "oidc-provider", SharedConfigurationJsonContext.Default.OidcProviderConfiguration), cancellationToken).ConfigureAwait(false);
        registry.Replace(snapshot.Documents.Select(document => new OidcRuntimeProvider(
            document.Value.ProviderId.ToString("D"), document.Value.ProviderType, document.Value.Name,
            document.Value.Authority, document.Value.ClientId, document.Value.Enabled, document.Value.ClientSecret))
            .Concat(snapshot.UnreadableKeys.Select(OidcRuntimeProvider.Unreadable)).ToArray());
        if (Volatile.Read(ref _onClientCertificateTrustRefreshed) is { } onTrustRefreshed)
        {
            var trustSnapshot = await documents.ReadReadableAsync(new ConfigurationCollection<ClientCertificateTrustProfile>(
                "client-certificate-trust", SharedConfigurationJsonContext.Default.ClientCertificateTrustProfile),
                cancellationToken).ConfigureAwait(false);
            onTrustRefreshed(trustSnapshot.Documents.Select(document => document.Value).ToArray());
        }
        Interlocked.Exchange(ref _generation, snapshot.Generation);
        MarkObserved(localWrites);
        return snapshot.Generation;
    }

    private void MarkObserved(long localWrites)
    {
        Interlocked.Exchange(ref _observedLocalWrites, localWrites);
        Interlocked.Exchange(ref _observedAt, TimeProvider.System.GetTimestamp());
    }

    public void Dispose() => _gate.Dispose();
}
