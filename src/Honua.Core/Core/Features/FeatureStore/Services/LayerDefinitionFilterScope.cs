// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Services;

public readonly record struct LayerReadSecurityTarget(
    MetadataV2Object Resource,
    MetadataV2Layer? Layer = null)
{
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
