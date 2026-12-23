// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed class FeatureServerReplicaServerStateCapturer : IReplicaServerStateCapturer
{
    private readonly IFeatureReader _featureReader;
    private readonly IFilterExpressionService _filterExpressionService;
    private readonly IReadOnlyDictionary<int, (MetadataV2Object Resource, MetadataV2Layer? Publication)> _layersByPublicLayerId;

    public FeatureServerReplicaServerStateCapturer(
        IFeatureReader featureReader,
        IFilterExpressionService filterExpressionService,
        IReadOnlyDictionary<int, (MetadataV2Object Resource, MetadataV2Layer? Publication)> layersByPublicLayerId)
    {
        _featureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        _filterExpressionService = filterExpressionService ?? throw new ArgumentNullException(nameof(filterExpressionService));
        _layersByPublicLayerId = layersByPublicLayerId
            ?? throw new ArgumentNullException(nameof(layersByPublicLayerId));
    }

    public async Task<IReadOnlyDictionary<(int PublicLayerId, long ObjectId), ReplicaConflictServerStateCapture>> CaptureAsync(
        ImmutableArray<ReplicaConflictCaptureTarget> targets,
        CancellationToken cancellationToken = default)
    {
        var states = new Dictionary<(int PublicLayerId, long ObjectId), ReplicaConflictServerStateCapture>();
        if (targets.IsDefaultOrEmpty)
        {
            return states;
        }

        foreach (var target in targets)
        {
            var key = (target.PublicLayerId, target.ObjectId);
            if (states.ContainsKey(key))
            {
                continue;
            }

            var feature = await ResolveAsync(target, cancellationToken).ConfigureAwait(false);
            if (feature is { } found)
            {
                states[key] = new ReplicaConflictServerStateCapture(
                    FeatureServerEndpoints.CaptureStateEnvelope(found),
                    FeatureStateToken.FromReadSnapshot(found));
            }
        }

        return states;
    }

    public async Task<IReadOnlyDictionary<long, ReplicaConflictStateTokenCapture>> CaptureTokensAsync(
        ImmutableArray<ReplicaConflictCaptureTarget> targets,
        CancellationToken cancellationToken = default)
    {
        var tokens = new Dictionary<long, ReplicaConflictStateTokenCapture>();
        if (targets.IsDefaultOrEmpty)
        {
            return tokens;
        }

        foreach (var target in targets)
        {
            if (tokens.ContainsKey(target.ObjectId))
            {
                continue;
            }

            var feature = await ResolveAsync(target, cancellationToken).ConfigureAwait(false);
            if (feature is { } found)
            {
                tokens[target.ObjectId] = new ReplicaConflictStateTokenCapture(
                    FeatureStateToken.FromReadSnapshot(found),
                    found.Id);
            }
        }

        return tokens;
    }

    private async Task<Feature?> ResolveAsync(
        ReplicaConflictCaptureTarget target,
        CancellationToken cancellationToken)
    {
        if (!_layersByPublicLayerId.TryGetValue(target.PublicLayerId, out var layer))
        {
            return null;
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
        return await GeoServicesFeatureObjectIdResolver.ResolveAsync(
            _featureReader,
            _filterExpressionService,
            layer.Resource,
            target.StorageLayerId,
            target.ObjectId,
            cancellationToken).ConfigureAwait(false);
    }
}
