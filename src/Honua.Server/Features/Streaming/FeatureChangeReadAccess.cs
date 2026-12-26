// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;

namespace Honua.Server.Features.Streaming;

// The layers whose recorded changes a caller may read. A change is delivered when the caller can read every dataset
// it can belong to, under the filters of the published layers that the caller reads.
internal sealed class FeatureChangeReadAccess
{
    private readonly Dictionary<int, ReadableDataset[]> _datasetsByLayer;
    private readonly (IRowLevelSecurityFilterSource, IFieldMaskSource, IFilterExpressionService) _policySources;
    private readonly Dictionary<ReadableDataset, StreamLayerReadPolicy?> _policies = [];

    private FeatureChangeReadAccess(ReadableDataset[] datasets, IServiceProvider services)
    {
        _datasetsByLayer = datasets.GroupBy(static dataset => dataset.LayerId)
            .ToDictionary(static layer => layer.Key, static layer => layer.ToArray());
        _policySources = (
            services.GetRequiredService<IRowLevelSecurityFilterSource>(),
            services.GetRequiredService<IFieldMaskSource>(),
            services.GetRequiredService<IFilterExpressionService>());
        LayerIds = [.. _datasetsByLayer.Keys];
    }

    public IReadOnlyList<int> LayerIds { get; }

    public static async Task<FeatureChangeReadAccess> ResolveAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.RequestServices;
        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var accessRefresh = AccessPolicyHelpers.CreateRefreshContext(context, services);
        var readable = new List<FeatureStreamEndpoints.StreamLayerDescriptor>();
        foreach (var service in snapshot.Graph.Services)
        {
            foreach (var layer in FeatureStreamEndpoints.ResolveServiceStreamLayers(snapshot, service))
            {
                if (FeatureStreamEndpoints.IsFeatureStreamLayer(layer.Resource.Type)
                    && await FeatureStreamEndpoints.IsAccessibleStreamLayerAsync(
                        accessRefresh, (context, service, layer), cancellationToken).ConfigureAwait(false))
                {
                    readable.Add(layer);
                }
            }
        }

        return new FeatureChangeReadAccess(InFullyReadableLayers(snapshot, GroupByDataset(snapshot, readable)), services);
    }

    public async Task<FeatureChangeEvent[]> ProjectAsync(
        IReadOnlyList<FeatureChangeEvent> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var routes = new Dictionary<(string Dataset, int Layer), StreamLayerReadPolicy>();
        foreach (var layerId in changes.Select(static change => change.LayerId).Distinct())
        {
            foreach (var (dataset, policy) in await ResolvePoliciesAsync(layerId, cancellationToken).ConfigureAwait(false))
            {
                routes[(dataset.Id, layerId)] = policy;
            }
        }

        var security = new StreamSubscriberSecurity([], routes, routes);
        return [.. changes.Select(change => Project(security, change)).OfType<FeatureChangeEvent>()];
    }

    // False when every readable layer has a rule that recorded changes cannot be checked against.
    public async Task<bool> HasLayerWithApplicableRulesAsync(CancellationToken cancellationToken)
    {
        foreach (var layerId in LayerIds)
        {
            if ((await ResolvePoliciesAsync(layerId, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static ReadableDataset[] GroupByDataset(
        MetadataV2GraphSnapshot snapshot, IEnumerable<FeatureStreamEndpoints.StreamLayerDescriptor> layers)
        => [.. layers
            .GroupBy(static layer => (layer.Resource.Metadata.Id, layer.LayerId))
            .Select(dataset => new ReadableDataset(
                dataset.Key.Id,
                dataset.Key.LayerId,
                [.. dataset.Select(layer => LayerReadSecurityTarget.ForLayer(snapshot, layer.Resource, layer.Publication!))]))];

    private static ReadableDataset[] InFullyReadableLayers(MetadataV2GraphSnapshot snapshot, ReadableDataset[] readable)
    {
        var readableIds = readable.Select(static dataset => (dataset.LayerId, dataset.Id)).ToHashSet();
        var storedLayers = snapshot.Graph.StorageBindings
            .Where(binding => binding.StorageLayerId is not null && CanSupplyChanges(snapshot, binding.ResourceId))
            .ToLookup(static binding => binding.StorageLayerId!.Value, static binding => binding.ResourceId);
        return [.. readable.Where(dataset => storedLayers.Contains(dataset.LayerId)
            && storedLayers[dataset.LayerId].All(id => readableIds.Contains((dataset.LayerId, id))))];
    }

    private static bool CanSupplyChanges(MetadataV2GraphSnapshot snapshot, string datasetId)
        => !snapshot.Index.ResourcesById.TryGetValue(datasetId, out var dataset)
            || FeatureStreamEndpoints.IsFeatureStreamLayer(dataset.Type);

    // Empty unless the rules of every dataset of the layer can be applied to recorded changes.
    private async Task<List<(ReadableDataset Dataset, StreamLayerReadPolicy Policy)>> ResolvePoliciesAsync(
        int layerId, CancellationToken cancellationToken)
    {
        var policies = new List<(ReadableDataset, StreamLayerReadPolicy)>();
        foreach (var dataset in _datasetsByLayer.GetValueOrDefault(layerId, []))
        {
            if (await ResolvePolicyAsync(dataset, cancellationToken).ConfigureAwait(false) is not { } policy)
            {
                return [];
            }

            policies.Add((dataset, policy));
        }

        return policies;
    }

    private async Task<StreamLayerReadPolicy?> ResolvePolicyAsync(ReadableDataset dataset, CancellationToken cancellationToken)
    {
        if (!_policies.TryGetValue(dataset, out var policy))
        {
            (policy, _) = await FeatureStreamEndpoints.ResolveSingleLayerPolicyAsync(
                dataset.Targets, _policySources, cancellationToken).ConfigureAwait(false);
            _policies.Add(dataset, policy);
        }

        return policy;
    }

    private static FeatureChangeEvent? Project(StreamSubscriberSecurity security, FeatureChangeEvent change)
    {
        var envelope = FeatureStreamPublisher.ToEnvelope(change) with { ServiceId = string.Empty };
        return security.PrepareDelivery(envelope, []) is { } readable
            ? change with
            {
                ChangedAttributes = readable.ChangedAttributes,
                PropertiesJson = readable.Attributes is { } attributes
                    ? JsonSerializer.Serialize(attributes, FeatureStreamJsonContext.Default.DictionaryStringJsonElement)
                    : null,
            }
            : null;
    }

    private sealed record ReadableDataset(string Id, int LayerId, LayerReadSecurityTarget[] Targets);
}
