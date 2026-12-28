// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Unit")]
public sealed class ZarrStoreCatalogGeoZarrRoundTripTests
{
    [UnitTest]
    public async Task SerializeAndDeserialize_WithGeoZarrMetadata_PreservesConventionsMultiscalesAndTms()
    {
        var spec = new GeoZarrFixtureSpec
        {
            Root = "geo/roundtrip",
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
        var original = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(GeoZarrFixtureBuilder.BuildV3MultiscalePyramid(spec)),
            "bucket",
            spec.Root);

        var json = ZarrStoreCatalogJsonContext.Serialize(original);
        var restored = ZarrStoreCatalogJsonContext.Deserialize(json);

        restored.GeoZarr.Should().NotBeNull();
        restored.GeoZarr!.Spatial.ProjCode.Should().Be("EPSG:3857");
        restored.GeoZarr.Spatial.ResolvedSrid.Should().Be(3857);
        restored.GeoZarr.Spatial.AffineTransform.Should().Equal(1000.0, 0.0, 0.0, 0.0, -1000.0, 64000.0);
        restored.GeoZarr.Multiscales!.Layout.Should().HaveCount(3);
        restored.GeoZarr.Multiscales.Layout[2].AssetPath.Should().Be("2");
        restored.GeoZarr.TileMatrixSet!.TileMatrices.Should().HaveCount(3);
    }

    [UnitTest]
    public async Task SerializeAndDeserialize_LegacyStoreWithoutGeoZarr_OmitsGeoZarrAndDeserializesCleanly()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            root: "legacy/grid",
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
        var legacy = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects),
            "bucket",
            "legacy/grid");

        var json = ZarrStoreCatalogJsonContext.Serialize(legacy);
        json.Should().NotContain("geoZarr");

        var restored = ZarrStoreCatalogJsonContext.Deserialize(json);
        restored.GeoZarr.Should().BeNull();
        restored.Srid.Should().Be(4326);
    }
}
