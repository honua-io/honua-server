// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Services;

public readonly record struct LayerReadSecurityTarget(
    MetadataV2Object Resource,
    MetadataV2Layer? Layer = null)
{
    private ImmutableArray<MetadataV2PermanentFilter> AnyLayerFilters { get; init; } = [];

    // A read that names no published layer of the resource could be serving any of them, so it is
    // held to the filters of all of them rather than to none.
    public static LayerReadSecurityTarget ForAnyLayer(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resource);
        return new LayerReadSecurityTarget(resource)
        {
            AnyLayerFilters = [.. snapshot.Index.PublicationsByResource[resource.Metadata.Id]
                .Where(publication => snapshot.IsRoutable(publication))
                .Select(static publication => publication.PermanentFilter)
                .OfType<MetadataV2PermanentFilter>()]
        };
    }

    internal static async Task<LayerReadSecurityTarget> ResolveAsync(
        IMetadataV2GraphProvider? v2Provider,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        if (LayerDefinitionFilterScope.CurrentFor(resource) is { } layer)
        {
            return new LayerReadSecurityTarget(resource, layer);
        }

        return v2Provider is null
            ? new LayerReadSecurityTarget(resource)
            : ForAnyLayer(await v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false), resource);
    }

    internal IEnumerable<MetadataV2PermanentFilter> PermanentFilters()
    {
        MetadataV2PermanentFilter?[] named = [Resource.PermanentFilter, Layer?.PermanentFilter];
        return named.OfType<MetadataV2PermanentFilter>()
            .Concat(AnyLayerFilters.IsDefault ? [] : AnyLayerFilters)
            .Where(static filter => !string.IsNullOrWhiteSpace(filter.Expression));
    }

    public void ValidateOwnership()
    {
        if (Layer is not null
            && !string.Equals(Layer.ResourceId, Resource.Metadata.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException("Layer publication does not belong to the supplied resource.");
        }
    }
}

public static class LayerDefinitionFilterScope
{
    private static readonly AsyncLocal<MetadataV2Layer?> AmbientLayer = new();

    public static MetadataV2Layer? Current => AmbientLayer.Value;

    public static MetadataV2Layer? CurrentFor(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var current = AmbientLayer.Value;
        return current is not null
               && string.Equals(current.ResourceId, resource.Metadata.Id, StringComparison.Ordinal)
            ? current
            : null;
    }

    public static IDisposable Push(MetadataV2Layer? layer)
    {
        var previous = AmbientLayer.Value;
        AmbientLayer.Value = layer;
        return new Scope(previous);
    }

    private sealed class Scope(MetadataV2Layer? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            AmbientLayer.Value = previous;
        }
    }
}
