// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.GeoZarr;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Formats;
using Xunit;

namespace Honua.Core.Tests.Raster.GeoZarr;

public sealed class GeoZarrMetadataParserTests
{
    private const string ValidV3GeoZarrJson = """
        {
          "zarr_format": 3,
          "node_type": "group",
          "attributes": {
            "zarr_conventions": [
              { "uuid": "f17cb550-5864-4468-aeb7-f3180cfb622f", "name": "proj" },
              { "uuid": "689b58e2-cf7b-45e0-9fff-9cfc0883d6b4", "name": "spatial" },
              { "uuid": "d35379db-88df-4056-af3a-620245f8e347", "name": "multiscales" }
            ],
            "proj:code": "EPSG:32633",
            "proj:wkt2": "PROJCRS[\"WGS 84 / UTM zone 33N\",ID[\"EPSG\",32633]]",
            "proj:projjson": { "type": "ProjectedCRS", "id": { "authority": "EPSG", "code": 32633 } },
            "spatial:dimensions": ["y", "x"],
            "spatial:transform": [10.0, 0.0, 500000.0, 0.0, -10.0, 5001000.0],
            "spatial:bbox": [500000.0, 5000000.0, 501000.0, 5001000.0],
            "spatial:shape": [100, 100],
            "spatial:registration": "pixel",
            "multiscales": {
              "resampling_method": "average",
              "layout": [
                { "asset": "0" },
                { "asset": "1", "derived_from": "0", "transform": { "scale": [2.0, 2.0] } }
              ]
            }
          }
        }
        """;

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParseJson_ValidV3AndV2GeoZarrConventions_ParsesCrsSpatialAndMultiscales()
    {
        var parsed = GeoZarrMetadataParser.ParseJson(Encoding.UTF8.GetBytes(ValidV3GeoZarrJson));

        parsed.Conventions.Should().HaveCount(3);
        parsed.Spatial.ProjCode.Should().Be("EPSG:32633");
        parsed.Spatial.ResolvedSrid.Should().Be(32633);
        parsed.Spatial.SpatialDimensions.Should().Equal("y", "x");
        parsed.Spatial.AffineTransform.Should().Equal(10.0, 0.0, 500000.0, 0.0, -10.0, 5001000.0);
        parsed.Spatial.SpatialBbox.Should().Equal(500000.0, 5000000.0, 501000.0, 5001000.0);
        parsed.Spatial.Registration.Should().Be("pixel");
        parsed.Multiscales!.Layout.Should().HaveCount(2);
        parsed.Multiscales.Layout[1].DerivedFrom.Should().Be("0");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParseJson_OgcCrs84AndNodeRegistration_ResolvesSrid4326AndNodeBounds()
    {
        var json = """
        {
          "zarr_conventions": [
            { "uuid": "f17cb550-5864-4468-aeb7-f3180cfb622f", "name": "proj" },
            { "uuid": "689b58e2-cf7b-45e0-9fff-9cfc0883d6b4", "name": "spatial" }
          ],
          "proj:code": "OGC:CRS84",
          "spatial:dimensions": ["lat", "lon"],
          "spatial:transform": [1.0, 0.0, 0.5, 0.0, -1.0, 9.5],
          "spatial:bbox": [0.0, 0.0, 10.0, 10.0],
          "spatial:shape": [10, 10],
          "spatial:registration": "node"
        }
        """;

        var parsed = GeoZarrMetadataParser.ParseJson(Encoding.UTF8.GetBytes(json));

        parsed.Spatial.ResolvedSrid.Should().Be(4326);
        parsed.Spatial.Registration.Should().Be("node");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"zarr_conventions":[{"uuid":"99999999-9999-9999-9999-999999999999","name":"custom"}]}""", GeoZarrReasonCodes.UnsupportedConvention)]
    [InlineData("""{"zarr_conventions":"not-an-array"}""", GeoZarrReasonCodes.MalformedConvention)]
    [InlineData("""{"proj:code":"EPSG:3857","proj:wkt2":"GEOGCRS[\"WGS 84\",ID[\"EPSG\",4326]]"}""", GeoZarrReasonCodes.ConflictingCrs)]
    [InlineData("""{"proj:code":"EPSG:3857","proj:projjson":{"id":{"authority":"EPSG","code":4326}}}""", GeoZarrReasonCodes.ConflictingCrs)]
    [InlineData("""{"proj:code":"EPSG:3857","crs_wkid":4326}""", GeoZarrReasonCodes.ConflictingCrs)]
    [InlineData("""{"proj:code":"INVALID:0"}""", GeoZarrReasonCodes.InvalidCrs)]
    [InlineData("""{"spatial:transform":[0.0,0.0,0.0,0.0,0.0,0.0]}""", GeoZarrReasonCodes.InvalidTransform)]
    [InlineData("""{"spatial:transform":[10.0,1.0,0.0,0.0,-10.0,100.0]}""", GeoZarrReasonCodes.InvalidTransform)]
    [InlineData("""{"spatial:transform_type":"polynomial"}""", GeoZarrReasonCodes.InvalidTransform)]
    [InlineData("""{"spatial:bbox":[10.0,0.0,5.0,10.0]}""", GeoZarrReasonCodes.InvalidSpatial)]
    [InlineData("""{"spatial:registration":"corner"}""", GeoZarrReasonCodes.InvalidSpatial)]
    [InlineData("""{"spatial:dimensions":["y","y"]}""", GeoZarrReasonCodes.InvalidSpatial)]
    [InlineData("""{"spatial:transform":[10.0,0.0,0.0,0.0,-10.0,100.0],"spatial:shape":[10,10],"spatial:bbox":[0.0,0.0,500.0,500.0]}""", GeoZarrReasonCodes.SpatialMismatch)]
    public void ParseJson_InvalidOrConflictingGeoZarrMetadata_FailsClosedWithReasonCode(string json, string expectedCode)
    {
        var act = () => GeoZarrMetadataParser.ParseJson(Encoding.UTF8.GetBytes(json));

        var ex = act.Should().Throw<System.IO.InvalidDataException>().Which;
        ex.Data[ZarrSupportMatrix.ReasonCodeKey].Should().Be(expectedCode);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("../other-tenant/secret")]
    [InlineData("level/../../escape")]
    [InlineData("/leading-slash")]
    [InlineData("windows\\backslash")]
    [InlineData("s3://bucket/key")]
    [InlineData("bad\u0000null")]
    [InlineData("dup//slash")]
    public void ParseJson_UnsafeMultiscaleAssetPath_FailsClosedWithUnsafeAssetCode(string maliciousAsset)
    {
        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["multiscales"] = new Dictionary<string, object>
            {
                ["layout"] = new object[] { new Dictionary<string, object> { ["asset"] = maliciousAsset } },
            },
        });

        var act = () => GeoZarrMetadataParser.ParseJson(payload);

        var ex = act.Should().Throw<System.IO.InvalidDataException>().Which;
        ex.Data[ZarrSupportMatrix.ReasonCodeKey].Should().Be(GeoZarrReasonCodes.UnsafeAssetPath);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParseJson_CyclicOrOversizedMultiscalesLayout_FailsClosed()
    {
        var cyclicJson = """
        {
          "multiscales": {
            "layout": [
              { "asset": "0", "derived_from": "1" },
              { "asset": "1", "derived_from": "0" }
            ]
          }
        }
        """;
        var cyclic = () => GeoZarrMetadataParser.ParseJson(Encoding.UTF8.GetBytes(cyclicJson));
        cyclic.Should().Throw<System.IO.InvalidDataException>()
            .Which.Data[ZarrSupportMatrix.ReasonCodeKey].Should().Be(GeoZarrReasonCodes.InvalidMultiscales);

        var levels = new List<object>();
        for (var i = 0; i < 33; i++)
        {
            levels.Add(new Dictionary<string, object> { ["asset"] = $"lvl{i}" });
        }

        var oversized = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["multiscales"] = new Dictionary<string, object> { ["layout"] = levels },
        });
        var act = () => GeoZarrMetadataParser.ParseJson(oversized);
        act.Should().Throw<System.IO.InvalidDataException>()
            .Which.Data[ZarrSupportMatrix.ReasonCodeKey].Should().Be(GeoZarrReasonCodes.InvalidMultiscales);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V3AndV2MultiscaleStores_HydrateLevelsAndTileMatrixSet()
    {
        var spec = new GeoZarrFixtureSpec
        {
            Root = "geo/pyramid",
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
        var extractor = new ZarrMetadataExtractor();

        var v3Meta = await extractor.ReadMetadataAsync(
            new InMemoryZarrRangeReader(GeoZarrFixtureBuilder.BuildV3MultiscalePyramid(spec)),
            "bucket",
            spec.Root);
        v3Meta.ZarrFormat.Should().Be(ZarrFormatVersion.V3);
        v3Meta.Srid.Should().Be(3857);
        v3Meta.Arrays.Should().HaveCount(3);
        v3Meta.GeoZarr.Should().NotBeNull();
        v3Meta.GeoZarr!.Multiscales!.Layout.Select(static l => l.ResolutionX).Should().Equal(1000.0, 2000.0, 4000.0);
        v3Meta.GeoZarr.TileMatrixSet!.TileMatrices.Select(static m => m.CellSize).Should().Equal(4000.0, 2000.0, 1000.0);

        var v2Meta = await extractor.ReadMetadataAsync(
            new InMemoryZarrRangeReader(GeoZarrFixtureBuilder.BuildV2MultiscaleGroupPyramid(spec, "temperature")),
            "bucket",
            spec.Root);
        v2Meta.ZarrFormat.Should().Be(ZarrFormatVersion.V2);
        v2Meta.PrimaryVariable.Should().Be("temperature");
        v2Meta.Arrays.Select(static a => a.Name).Should().Equal("temperature", "r1/temperature", "r2/temperature");
        v2Meta.GeoZarr!.Multiscales!.Layout.Select(static l => l.ResolutionX).Should().Equal(1000.0, 2000.0, 4000.0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_ChildLevelWithConflictingCrs_FailsClosed()
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["bad/zarr.json"] = Encoding.UTF8.GetBytes("""
            {
              "zarr_format": 3,
              "node_type": "group",
              "attributes": {
                "proj:code": "EPSG:3857",
                "spatial:dimensions": ["y", "x"],
                "multiscales": { "layout": [{ "asset": "0" }] }
              }
            }
            """),
            ["bad/0/zarr.json"] = Encoding.UTF8.GetBytes("""
            {
              "zarr_format": 3,
              "node_type": "array",
              "shape": [8, 8],
              "data_type": "float32",
              "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [8, 8] } },
              "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } },
              "fill_value": 0,
              "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }],
              "dimension_names": ["y", "x"],
              "attributes": { "proj:code": "EPSG:4326" }
            }
            """),
        };

        var act = () => new ZarrMetadataExtractor().ReadMetadataAsync(new InMemoryZarrRangeReader(objects), "bucket", "bad");

        var ex = await act.Should().ThrowAsync<System.IO.InvalidDataException>();
        ex.Which.Data[ZarrSupportMatrix.ReasonCodeKey].Should().Be(GeoZarrReasonCodes.ConflictingCrs);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_OddBaseWidthPyramidWithoutLevelBbox_DerivesOverviewBboxWithoutSpatialMismatch()
    {
        var objects = BuildOddWidthPyramidObjects(overviewExplicitBboxJson: null);

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects),
            "bucket",
            "odd");

        metadata.Extent.XMin.Should().Be(0.0);
        metadata.Extent.YMin.Should().Be(0.0);
        metadata.Extent.XMax.Should().Be(10010.0);
        metadata.Extent.YMax.Should().Be(1000.0);
        metadata.GeoZarr.Should().NotBeNull();
        var layout = metadata.GeoZarr!.Multiscales!.Layout;
        layout.Should().HaveCount(2);
        layout[0].SpatialShape.Should().Equal(100, 1001);
        layout[0].SpatialBbox.Should().Equal(0.0, 0.0, 10010.0, 1000.0);
        layout[1].SpatialShape.Should().Equal(50, 501);
        layout[1].ResolutionX.Should().Be(20.0);
        layout[1].ResolutionY.Should().Be(20.0);
        layout[1].SpatialBbox.Should().Equal(0.0, 0.0, 10020.0, 1000.0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_OverviewWithMismatchedExplicitLevelBbox_FailsClosedWithSpatialMismatch()
    {
        var objects = BuildOddWidthPyramidObjects(overviewExplicitBboxJson: "[0.0, 0.0, 5000.0, 1000.0]");

        var act = () => new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects),
            "bucket",
            "odd");

        var ex = await act.Should().ThrowAsync<System.IO.InvalidDataException>();
        ex.Which.Data[ZarrSupportMatrix.ReasonCodeKey].Should().Be(GeoZarrReasonCodes.SpatialMismatch);
    }

    private static Dictionary<string, byte[]> BuildOddWidthPyramidObjects(string? overviewExplicitBboxJson)
    {
        var overviewAttrs = overviewExplicitBboxJson is null ? "{}" : $$"""{"spatial:bbox":{{overviewExplicitBboxJson}}}""";
        return new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["odd/zarr.json"] = Encoding.UTF8.GetBytes("""
                {
                  "zarr_format": 3, "node_type": "group",
                  "attributes": {
                    "proj:code": "EPSG:3857", "spatial:dimensions": ["y", "x"],
                    "spatial:transform": [10.0, 0.0, 0.0, 0.0, -10.0, 1000.0],
                    "spatial:bbox": [0.0, 0.0, 10010.0, 1000.0],
                    "multiscales": { "layout": [{ "asset": "0" }, { "asset": "1", "derived_from": "0", "transform": { "scale": [2.0, 2.0] } }] }
                  }
                }
                """),
            ["odd/0/zarr.json"] = BuildSimpleV3ArrayJson(100, 1001, "{}"),
            ["odd/1/zarr.json"] = BuildSimpleV3ArrayJson(50, 501, overviewAttrs),
        };
    }

    private static byte[] BuildSimpleV3ArrayJson(int rows, int cols, string attributesJson)
        => Encoding.UTF8.GetBytes($$"""
            {
              "zarr_format": 3, "node_type": "array", "shape": [{{rows}}, {{cols}}], "data_type": "float32",
              "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [{{rows}}, {{cols}}] } },
              "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } },
              "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }],
              "dimension_names": ["y", "x"], "attributes": {{attributesJson}}
            }
            """);

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V2ConsolidatedWithSortedCoordinateArrays_Skips1DCoordinatesAndPicksTemperature()
    {
        var extractor = new ZarrMetadataExtractor();

        var multiscale = await extractor.ReadMetadataAsync(
            new InMemoryZarrRangeReader(BuildV2MultiscaleConsolidatedStore("geo/v2ms")),
            "bucket",
            "geo/v2ms");
        AssertConsolidatedMultiscaleMetadata(multiscale);

        var singleScale = await extractor.ReadMetadataAsync(
            new InMemoryZarrRangeReader(BuildV2SingleScaleConsolidatedStore("geo/v2ss")),
            "bucket",
            "geo/v2ss");
        singleScale.PrimaryVariable.Should().Be("temperature");
        singleScale.GeoZarr!.Spatial.SpatialShape.Should().Equal(16, 32);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_V3ConsolidatedWithSortedCoordinateArrays_Skips1DCoordinatesAndPicksTemperature()
    {
        var extractor = new ZarrMetadataExtractor();

        var multiscale = await extractor.ReadMetadataAsync(
            new InMemoryZarrRangeReader(BuildV3MultiscaleConsolidatedStore("geo/v3ms")),
            "bucket",
            "geo/v3ms");
        AssertConsolidatedMultiscaleMetadata(multiscale);

        var singleScale = await extractor.ReadMetadataAsync(
            new InMemoryZarrRangeReader(BuildV3SingleScaleConsolidatedStore("geo/v3ss")),
            "bucket",
            "geo/v3ss");
        singleScale.PrimaryVariable.Should().Be("temperature");
        singleScale.GeoZarr!.Spatial.SpatialShape.Should().Equal(16, 32);
    }

    private static void AssertConsolidatedMultiscaleMetadata(ZarrStoreMetadata metadata)
    {
        metadata.PrimaryVariable.Should().Be("temperature");
        var layout = metadata.GeoZarr!.Multiscales!.Layout;
        layout.Select(static l => l.AssetPath).Should().Equal("0", "1");
        layout[0].SpatialShape.Should().Equal(16, 32);
        layout[1].SpatialShape.Should().Equal(8, 16);

        var matrices = metadata.GeoZarr.TileMatrixSet!.TileMatrices;
        matrices.Should().HaveCount(2);
        matrices[0].Should().Match<GeoZarrTileMatrixDescriptor>(m =>
            m.AssetPath == "1" && m.TileWidth == 4 && m.TileHeight == 4 && m.MatrixWidth == 4 && m.MatrixHeight == 2);
        matrices[1].Should().Match<GeoZarrTileMatrixDescriptor>(m =>
            m.AssetPath == "0" && m.TileWidth == 8 && m.TileHeight == 8 && m.MatrixWidth == 4 && m.MatrixHeight == 2);
    }

    private const string TwoLevelMultiscalesAttribute =
        """, "multiscales": { "layout": [{ "asset": "0" }, { "asset": "1", "derived_from": "0", "transform": { "scale": [2.0, 2.0] } }] }""";

    private static Dictionary<string, byte[]> BuildV2MultiscaleConsolidatedStore(string root)
        => BuildV2ConsolidatedStore(
            root,
            TwoLevelMultiscalesAttribute,
            $$"""
            "0/.zgroup": { "zarr_format": 2 },
            "0/.zattrs": {},
            {{V2GroupArrays("0/", (16, 32, 8))}},
            "1/.zgroup": { "zarr_format": 2 },
            "1/.zattrs": {},
            {{V2GroupArrays("1/", (8, 16, 4))}}
            """);

    private static Dictionary<string, byte[]> BuildV2SingleScaleConsolidatedStore(string root)
        => BuildV2ConsolidatedStore(root, string.Empty, V2GroupArrays(string.Empty, (16, 32, 8)));

    private static Dictionary<string, byte[]> BuildV2ConsolidatedStore(string root, string multiscalesAttr, string entries)
    {
        var json = $$"""
            {
              "zarr_consolidated_format": 1,
              "metadata": {
                ".zgroup": { "zarr_format": 2 },
                ".zattrs": {
                  "proj:code": "EPSG:4326",
                  "spatial:dimensions": ["lat", "lon"],
                  "spatial:bbox": [-10.0, 40.0, 10.0, 60.0]{{multiscalesAttr}}
                },
                {{entries}}
              }
            }
            """;
        return new(StringComparer.Ordinal) { [$"{root}/.zmetadata"] = Encoding.UTF8.GetBytes(json) };
    }

    private static string V2GroupArrays(string prefix, (int Rows, int Cols, int Chunk) grid)
        => $$"""
            "{{prefix}}lat/.zarray": { "zarr_format": 2, "shape": [{{grid.Rows}}], "chunks": [{{grid.Rows}}], "dtype": "<f4", "compressor": null, "fill_value": null, "filters": null, "order": "C" },
            "{{prefix}}lat/.zattrs": { "_ARRAY_DIMENSIONS": ["lat"] },
            "{{prefix}}lon/.zarray": { "zarr_format": 2, "shape": [{{grid.Cols}}], "chunks": [{{grid.Cols}}], "dtype": "<f4", "compressor": null, "fill_value": null, "filters": null, "order": "C" },
            "{{prefix}}lon/.zattrs": { "_ARRAY_DIMENSIONS": ["lon"] },
            "{{prefix}}temperature/.zarray": { "zarr_format": 2, "shape": [{{grid.Rows}}, {{grid.Cols}}], "chunks": [{{grid.Chunk}}, {{grid.Chunk}}], "dtype": "<f4", "compressor": null, "fill_value": null, "filters": null, "order": "C" },
            "{{prefix}}temperature/.zattrs": { "_ARRAY_DIMENSIONS": ["lat", "lon"] }
            """;

    private static Dictionary<string, byte[]> BuildV3MultiscaleConsolidatedStore(string root)
        => BuildV3ConsolidatedStore(
            root,
            TwoLevelMultiscalesAttribute,
            $$"""
            "0": { "zarr_format": 3, "node_type": "group", "attributes": {} },
            {{V3GroupArrays("0/", (16, 32, 8))}},
            "1": { "zarr_format": 3, "node_type": "group", "attributes": {} },
            {{V3GroupArrays("1/", (8, 16, 4))}}
            """);

    private static Dictionary<string, byte[]> BuildV3SingleScaleConsolidatedStore(string root)
        => BuildV3ConsolidatedStore(root, string.Empty, V3GroupArrays(string.Empty, (16, 32, 8)));

    private static Dictionary<string, byte[]> BuildV3ConsolidatedStore(string root, string multiscalesAttr, string entries)
    {
        var json = $$"""
            {
              "zarr_format": 3,
              "node_type": "group",
              "attributes": {
                "proj:code": "EPSG:4326",
                "spatial:dimensions": ["lat", "lon"],
                "spatial:bbox": [-10.0, 40.0, 10.0, 60.0]{{multiscalesAttr}}
              },
              "consolidated_metadata": {
                "must_understand": false,
                "kind": "inline",
                "metadata": {
                  {{entries}}
                }
              }
            }
            """;
        return new(StringComparer.Ordinal) { [$"{root}/zarr.json"] = Encoding.UTF8.GetBytes(json) };
    }

    private static string V3GroupArrays(string prefix, (int Rows, int Cols, int Chunk) grid)
        => $$"""
            "{{prefix}}lat": { "zarr_format": 3, "node_type": "array", "shape": [{{grid.Rows}}], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [{{grid.Rows}}] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat"] },
            "{{prefix}}lon": { "zarr_format": 3, "node_type": "array", "shape": [{{grid.Cols}}], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [{{grid.Cols}}] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lon"] },
            "{{prefix}}temperature": { "zarr_format": 3, "node_type": "array", "shape": [{{grid.Rows}}, {{grid.Cols}}], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [{{grid.Chunk}}, {{grid.Chunk}}] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat", "lon"] }
            """;
}
