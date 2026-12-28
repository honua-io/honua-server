// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Protocol(TestProtocols.MapServer)]
public sealed class MapServerExportTilesScaleRangeTests
{
    [UnitTest]
    public void FilterRenderLayersForTileZoom_FiltersLayersOutsideMinAndMaxScale()
    {
        var overviewOnly = LayerWithScaleRange(layerId: 1, minScale: 0, maxScale: 100_000_000);
        var midRangeOnly = LayerWithScaleRange(layerId: 2, minScale: 200_000_000, maxScale: 50_000_000);
        var detailOnly = LayerWithScaleRange(layerId: 3, minScale: 50_000_000, maxScale: 0);
        var unrestricted = LayerWithScaleRange(layerId: 4, minScale: 0, maxScale: 0);
        RasterMapRenderingPipeline.RenderLayerDescriptor[] all =
            [overviewOnly, midRangeOnly, detailOnly, unrestricted];

        // Zoom 0 scale ~591M: overviewOnly (maxScale 100M) and unrestricted visible; mid/detail excluded.
        MapServerEndpoints.FilterRenderLayersForTileZoom(all, z: 0)
            .Select(static layer => layer.LayerId)
            .Should().Equal(1, 4);

        // Zoom 2 scale ~147.9M: overviewOnly, midRangeOnly (50M..200M), and unrestricted visible; detail excluded.
        MapServerEndpoints.FilterRenderLayersForTileZoom(all, z: 2)
            .Select(static layer => layer.LayerId)
            .Should().Equal(1, 2, 4);

        // Zoom 5 scale ~18.5M: detailOnly (minScale 50M) and unrestricted visible; overview/mid excluded.
        MapServerEndpoints.FilterRenderLayersForTileZoom(all, z: 5)
            .Select(static layer => layer.LayerId)
            .Should().Equal(3, 4);
    }

    private static RasterMapRenderingPipeline.RenderLayerDescriptor LayerWithScaleRange(
        int layerId,
        double minScale,
        double maxScale)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"res-{layerId}", Name = $"layer-{layerId}" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point
            },
            Display = new MetadataV2ObjectDisplay
            {
                MinScale = minScale,
                MaxScale = maxScale
            }
        };
        return new RasterMapRenderingPipeline.RenderLayerDescriptor(
            layerId,
            HasGeometry: true,
            MetadataV2GeometryType.Point,
            Resource: resource);
    }
}
