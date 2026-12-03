// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

public sealed class MigrationSourceCrsPreservationTests
{
    [UnitTest]
    public void GeoservicesImportRequest_TargetSrid_DefaultsToNullToPreserveSourceCrs()
    {
        var request = new GeoservicesImportRequest
        {
            ServiceUrl = "https://example.test/arcgis/rest/services/Parcels/FeatureServer",
            LayerId = 0,
            TableName = "parcels"
        };

        request.TargetSrid.Should().BeNull();
    }

    [UnitTest]
    public void ResolveTargetSrid_NoExplicitTarget_PreservesLayerSourceSrid()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 0,
            Name = "Parcels",
            SpatialReferenceWkid = 2263
        };

        GeoservicesImportService.ResolveTargetSrid(null, layerInfo).Should().Be(2263);
    }

    [UnitTest]
    public void ResolveTargetSrid_NoExplicitTargetAndNullLayerWkid_FallsBackToExtentSrid()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 0,
            Name = "Parcels",
            SpatialReferenceWkid = null,
            Extent = new GeoServicesExtent
            {
                Xmin = 0,
                Ymin = 0,
                Xmax = 10,
                Ymax = 10,
                SpatialReferenceWkid = 3857
            }
        };

        GeoservicesImportService.ResolveTargetSrid(null, layerInfo).Should().Be(3857);
    }

    [UnitTest]
    public void ResolveTargetSrid_ExplicitTarget_HonorsRequestedReprojection()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 0,
            Name = "Parcels",
            SpatialReferenceWkid = 2263
        };

        GeoservicesImportService.ResolveTargetSrid(4326, layerInfo).Should().Be(4326);
    }

    [UnitTest]
    public void ResolveTargetSrid_NoSourceAndNoTarget_FallsBackTo4326()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 0,
            Name = "TableWithoutGeometry"
        };

        GeoservicesImportService.ResolveTargetSrid(null, layerInfo).Should().Be(4326);
    }

    [UnitTest]
    public void ResolveTargetSrid_NoExplicitTargetWithWebMercatorAlias102100_NormalizesTo3857()
    {
        var layerInfo = new GeoservicesLayerInfo
        {
            Id = 0,
            Name = "WebMercatorLayer",
            SpatialReferenceWkid = 102100
        };
        var extentOnlyAlias = new GeoservicesLayerInfo
        {
            Id = 1,
            Name = "WebMercatorExtentLayer",
            SpatialReferenceWkid = null,
            Extent = new GeoServicesExtent
            {
                Xmin = -100,
                Ymin = -100,
                Xmax = 100,
                Ymax = 100,
                SpatialReferenceWkid = 102113
            }
        };

        GeoservicesImportService.ResolveTargetSrid(null, layerInfo).Should().Be(3857);
        GeoservicesImportService.ResolveTargetSrid(null, extentOnlyAlias).Should().Be(3857);
    }

    [UnitTest]
    public void ResolveWorkspaceSrid_NoExplicitTarget_PreservesWorkspaceLayerSourceSrid()
    {
        var layers = new[]
        {
            new GeoServerLayerInfo { Name = "other", WorkspaceName = "other_ws", SRS = "EPSG:4326" },
            new GeoServerLayerInfo { Name = "parcels", WorkspaceName = "city", SRS = "EPSG:2263" }
        };

        GeoServerCatalogSridResolver.ResolveWorkspaceSrid(layers, "city", null).Should().Be(2263);
        GeoServerCatalogSridResolver.ResolveWorkspaceSrid(layers, "city", 3857).Should().Be(3857);
        GeoServerCatalogSridResolver.ResolveWorkspaceSrid(layers, "empty_ws", null).Should().Be(4326);
    }

    [UnitTest]
    public void ResolveLayerGroupSrid_NoExplicitTarget_PreservesBoundsOrMemberLayerSourceSrid()
    {
        var layers = new[]
        {
            new GeoServerLayerInfo { Name = "roads", WorkspaceName = "city", SRS = "EPSG:26918" }
        };
        var withBounds = new GeoServerLayerGroupInfo
        {
            Name = "basemap",
            WorkspaceName = "city",
            Bounds = new GeoServerBoundingBox { CRS = "EPSG:3857" }
        };
        var withoutBounds = new GeoServerLayerGroupInfo
        {
            Name = "basemap",
            WorkspaceName = "city",
            Layers = [new GeoServerLayerGroupEntry { Name = "roads", WorkspaceName = "city", Type = "layer" }]
        };

        GeoServerCatalogSridResolver.ResolveLayerGroupSrid(withBounds, layers, null).Should().Be(3857);
        GeoServerCatalogSridResolver.ResolveLayerGroupSrid(withoutBounds, layers, null).Should().Be(26918);
        GeoServerCatalogSridResolver.ResolveLayerGroupSrid(withBounds, layers, 4326).Should().Be(4326);
    }
}
