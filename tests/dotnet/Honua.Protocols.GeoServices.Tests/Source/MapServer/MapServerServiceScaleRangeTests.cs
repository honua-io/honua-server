// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

public sealed class MapServerServiceScaleRangeTests
{
    [UnitTest]
    public void ResolveServiceMinScale_OneLayerUnlimited_LeavesServiceUnlimited()
    {
        var layers = new[] { DrawableLayer(minScale: 25_000), DrawableLayer() };

        MapServerEndpoints.ResolveServiceMinScale(layers).Should().BeNull();
    }

    [UnitTest]
    public void ResolveServiceMinScale_EveryLayerLimited_TakesTheWidestLimit()
    {
        var layers = new[] { DrawableLayer(minScale: 25_000), DrawableLayer(minScale: 100_000) };

        MapServerEndpoints.ResolveServiceMinScale(layers).Should().Be(100_000);
    }

    [UnitTest]
    public void ResolveServiceMaxScale_OneLayerUnlimited_LeavesServiceUnlimited()
    {
        var layers = new[] { DrawableLayer(maxScale: 1_000), DrawableLayer() };

        MapServerEndpoints.ResolveServiceMaxScale(layers).Should().BeNull();
    }

    [UnitTest]
    public void ResolveServiceMaxScale_EveryLayerLimited_TakesTheWidestLimit()
    {
        var layers = new[] { DrawableLayer(maxScale: 1_000), DrawableLayer(maxScale: 5_000) };

        MapServerEndpoints.ResolveServiceMaxScale(layers).Should().Be(1_000);
    }

    [UnitTest]
    public void ResolveServiceMinScale_UnlimitedTableWithoutGeometry_DoesNotWidenTheService()
    {
        var layers = new[] { DrawableLayer(minScale: 25_000), TableLayer() };

        MapServerEndpoints.ResolveServiceMinScale(layers).Should().Be(25_000);
    }

    private static MapServerEndpoints.MapServerMetadataLayerDescriptor DrawableLayer(
        double? minScale = null, double? maxScale = null)
        => Descriptor(new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = Guid.NewGuid().ToString("N"), Name = "drawable" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
            Display = new MetadataV2ObjectDisplay { MinScale = minScale, MaxScale = maxScale },
        });

    private static MapServerEndpoints.MapServerMetadataLayerDescriptor TableLayer()
        => Descriptor(new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = Guid.NewGuid().ToString("N"), Name = "table" },
            Type = MetadataV2ObjectType.FeatureDataset,
        });

    private static MapServerEndpoints.MapServerMetadataLayerDescriptor Descriptor(MetadataV2Object resource)
        => new(0, 0, resource.Metadata.Name, new MetadataV2Layer(), resource);
}
