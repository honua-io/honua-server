// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.Metadata.Caching;

public sealed class CachingMetadataV2GraphProvider : IMetadataV2GraphProvider
{
    private readonly IMetadataV2GraphProvider _inner;
    private readonly MetadataV2GraphSnapshotCache _cache;
    private readonly string _environment;
    private readonly Func<CancellationToken, ValueTask<MetadataV2GraphSnapshot>> _loadCurrent;
    private readonly IConfigurationGenerationSource? _generationSource;
    private readonly CatalogRevisionLagTracker? _revisionLagTracker;
    private readonly string? _managedFeatureSchema;

    public CachingMetadataV2GraphProvider(
        IMetadataV2GraphProvider inner,
        MetadataV2GraphSnapshotCache cache,
        string environment)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _environment = string.IsNullOrWhiteSpace(environment)
            ? throw new ArgumentException("Environment must be set.", nameof(environment))
            : environment;
        _loadCurrent = _inner.GetCurrentAsync;
    }

    // A coalesced load outlives the caller, so it opens its own scope instead of using a request-scoped connection.
    public CachingMetadataV2GraphProvider(
        IMetadataV2GraphProvider inner,
        MetadataV2GraphSnapshotCache cache,
        string environment,
        IServiceScopeFactory loadScopeFactory,
        Func<IServiceProvider, IMetadataV2GraphProvider> resolveLoader)
        : this(inner, cache, environment)
    {
        ArgumentNullException.ThrowIfNull(loadScopeFactory);
        ArgumentNullException.ThrowIfNull(resolveLoader);
        _loadCurrent = async cancellationToken =>
        {
            await using var scope = loadScopeFactory.CreateAsyncScope();
            return await resolveLoader(scope.ServiceProvider)
                .GetCurrentAsync(cancellationToken)
                .ConfigureAwait(false);
        };
    }

    public CachingMetadataV2GraphProvider(
        IMetadataV2GraphProvider inner,
        MetadataV2GraphSnapshotCache cache,
        MetadataV2GraphCacheConfiguration configuration)
        : this(inner, cache, configuration.Environment, configuration.LoadScopeFactory, configuration.ResolveLoader)
    {
        _generationSource = configuration.GenerationSource;
        _revisionLagTracker = configuration.RevisionLagTracker;
        _managedFeatureSchema = configuration.ManagedFeatureSchema;
    }

    public async ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        MetadataV2GraphSnapshot snapshot;
        if (_generationSource is null)
        {
            snapshot = await _cache.GetOrLoadAsync(_environment, _loadCurrent, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var generation = await _generationSource.GetGenerationAsync(cancellationToken).ConfigureAwait(false);
            var cache = _cache.ForGeneration(_environment, generation);
            cache.RenewExpired(_environment);
            snapshot = await cache.GetOrLoadAsync(_environment, _loadCurrent, cancellationToken).ConfigureAwait(false);
        }

        _revisionLagTracker?.RecordRevisionServed(new CatalogRevisionObservation
        {
            Revision = snapshot.Revision,
            GeneratedAt = snapshot.Graph.GeneratedAt,
            LoadedAt = snapshot.LoadedAt,
        });
        // The cached snapshot is shared, and the request that loaded it may have used another feature schema.
        return _managedFeatureSchema is null ? snapshot : snapshot.WithManagedFeatureSchema(_managedFeatureSchema);
    }

    public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
        => _inner.GetByRevisionAsync(revision, cancellationToken);
}
