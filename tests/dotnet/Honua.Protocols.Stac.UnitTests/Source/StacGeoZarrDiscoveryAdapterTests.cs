// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.GeoZarr;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Protocols.Stac.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Protocol(TestProtocols.Stac)]
[Operation(Operations.StacSearch)]
public sealed class StacGeoZarrDiscoveryAdapterTests
{
    private static readonly double[] ExpectedProjBbox = [0.0, 0.0, 64000.0, 64000.0];
    private static readonly string[] ExpectedProjCodes = ["EPSG:3857"];
    private static readonly double[] ExpectedGsd = [1000.0, 2000.0, 4000.0];

    [UnitTest]
    public async Task Build_GeoZarrMultiscaleStore_EmitsProjectionExtensionAssetRolesAndResolutions()
    {
        var spec = new GeoZarrFixtureSpec
        {
            Root = "stac/geozarr",
            BaseRows = 64,
            BaseCols = 64,
            ChunkSize = 32,
            Srid = 3857,
            XMin = 0,
            YMin = 0,
            XMax = 64000,
            YMax = 64000,
            LevelCount = 3,
        };
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(GeoZarrFixtureBuilder.BuildV3MultiscalePyramid(spec)),
            "bucket",
            spec.Root);

        var projection = StacGeoZarrDiscoveryAdapter.Build(metadata, "https://example.test/ogc/coverages/collections/77");

        projection.Should().NotBeNull();
        projection!.StacExtensions.Should().Contain(GeoZarrDiscoveryMetadata.StacProjectionExtensionUri);
        projection.ItemProperties["proj:code"].Should().Be("EPSG:3857");
        projection.ItemProperties["proj:epsg"].Should().Be(3857);
        projection.ItemProperties["proj:transform"].Should().BeEquivalentTo(new[] { 1000.0, 0.0, 0.0, 0.0, -1000.0, 64000.0 });
        projection.ItemProperties["proj:bbox"].Should().BeEquivalentTo(ExpectedProjBbox);
        projection.ItemProperties["gsd"].Should().Be(1000.0);

        projection.Asset.Href.Should().Be("https://example.test/ogc/coverages/collections/77");
        projection.Asset.Type.Should().Be(StacGeoZarrDiscoveryAdapter.ZarrMediaType);
        projection.Asset.Roles!.Value.Should().Equal("data", "geozarr");

        projection.CollectionSummaries["proj:code"].Should().BeEquivalentTo(ExpectedProjCodes);
        projection.CollectionSummaries["gsd"].Should().BeEquivalentTo(ExpectedGsd);
        projection.TileMatrixSet.Should().NotBeNull();
        projection.TileMatrixSet!.TileMatrices.Should().HaveCount(3);
    }

    [UnitTest]
    public async Task Build_NonGeoZarrStore_ReturnsNull()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "stac/plain",
            rows: 8,
            cols: 8,
            chunkRows: 4,
            chunkCols: 4,
            sample: static (r, c) => r + c,
            srid: 4326,
            xMin: 0,
            yMin: 0,
            xMax: 8,
            yMax: 8);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects),
            "bucket",
            "stac/plain");

        StacGeoZarrDiscoveryAdapter.Build(metadata, "https://example.test/ogc/coverages/collections/1")
            .Should()
            .BeNull();
    }
}
