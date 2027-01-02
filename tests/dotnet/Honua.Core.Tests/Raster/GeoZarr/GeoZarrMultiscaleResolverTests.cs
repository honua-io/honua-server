// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.GeoZarr;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Formats;
using Xunit;

namespace Honua.Core.Tests.Raster.GeoZarr;

public sealed class GeoZarrMultiscaleResolverTests
{
    private static GeoZarrFixtureSpec CreatePyramidSpec(string root, int srid = 3857)
        => new()
        {
            Root = root,
            BaseRows = 64,
            BaseCols = 64,
            ChunkSize = 32,
            Srid = srid,
            XMin = 0,
            YMin = 0,
            XMax = 64000,
            YMax = 64000,
            LevelCount = 3,
        };

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Plan_CoarseMidAndFineTargets_SelectsMatchingOverviewLevelAndReadsOnlyThatLevel()
    {
        var spec = CreatePyramidSpec("geo/select");
        var reader = new CountingZarrRangeReader(GeoZarrFixtureBuilder.BuildV3MultiscalePyramid(spec));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", spec.Root);

        var coarse = PlanFor16Px(metadata, new ZarrTileBounds(0, 0, 64000, 64000));
        coarse.MultiscaleAssetPath.Should().Be("2");
        coarse.Plan.Array.Name.Should().Be("2");
        coarse.CellWidth.Should().Be(4000.0);
        await ReadAndAssertOnlyPrefixAsync((reader, spec.Root, metadata), coarse, "geo/select/2/c/");

        var mid = PlanFor16Px(metadata, new ZarrTileBounds(0, 32000, 32000, 64000));
        mid.MultiscaleAssetPath.Should().Be("1");
        mid.CellWidth.Should().Be(2000.0);

        var fine = PlanFor16Px(metadata, new ZarrTileBounds(0, 48000, 16000, 64000));
        fine.MultiscaleAssetPath.Should().Be("0");
        fine.CellWidth.Should().Be(1000.0);
        await ReadAndAssertOnlyPrefixAsync((reader, spec.Root, metadata), fine, "geo/select/0/c/");
    }

    private static ZarrTileSlicePlan PlanFor16Px(Honua.Core.Features.Raster.Domain.ZarrStoreMetadata metadata, ZarrTileBounds bounds)
    {
        var result = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = bounds,
            MaxOutputBytes = 4L * 1024L * 1024L,
            TargetPixelWidth = 16,
            TargetPixelHeight = 16,
        });
        result.Plan.Should().NotBeNull(result.Error);
        return result.Plan!;
    }

    private static async Task ReadAndAssertOnlyPrefixAsync(
        (CountingZarrRangeReader Reader, string Root, Honua.Core.Features.Raster.Domain.ZarrStoreMetadata Metadata) context,
        ZarrTileSlicePlan slice,
        string expectedPrefix)
    {
        context.Reader.ResetCounts();
        await new ZarrSubsetReader().ReadSubsetAsync(new ZarrSubsetReadParameters
        {
            Reader = context.Reader,
            Bucket = "bucket",
            RootPath = context.Root,
            Metadata = context.Metadata,
            Request = slice.Plan.Request,
        });
        context.Reader.KeysRead.Should().NotBeEmpty();
        context.Reader.KeysRead.Should().OnlyContain(key => key.StartsWith(expectedPrefix, System.StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Plan_GroupPerLevelVariable_SelectsOverviewArrayForLogicalVariableAndNativeWhenUnscaled()
    {
        var spec = CreatePyramidSpec("geo/groups");
        var reader = new CountingZarrRangeReader(GeoZarrFixtureBuilder.BuildV2MultiscaleGroupPyramid(spec, "temperature"));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", spec.Root);

        var coarse = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Variable = "temperature",
            Bounds = new ZarrTileBounds(0, 0, 64000, 64000),
            MaxOutputBytes = 4L * 1024L * 1024L,
            TargetPixelWidth = 16,
            TargetPixelHeight = 16,
        });
        coarse.Plan!.MultiscaleAssetPath.Should().Be("r2");
        coarse.Plan.Plan.Array.Name.Should().Be("r2/temperature");

        var native = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Variable = "temperature",
            Bounds = new ZarrTileBounds(0, 0, 64000, 64000),
            MaxOutputBytes = 4L * 1024L * 1024L,
            TargetPixelWidth = null,
            TargetPixelHeight = null,
        });
        native.Plan!.MultiscaleAssetPath.Should().Be("r0");
        native.Plan.Plan.Array.Name.Should().Be("temperature");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoveryProjection_MultiscaleStore_EmitsMatchingCrsRolesResolutionsAndTms()
    {
        var spec = CreatePyramidSpec("geo/discover");
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(GeoZarrFixtureBuilder.BuildV3MultiscalePyramid(spec)),
            "bucket",
            spec.Root);

        var discovery = GeoZarrDiscoveryProjection.Project(metadata);

        discovery.Should().NotBeNull();
        discovery!.ProjCode.Should().Be("EPSG:3857");
        discovery.ProjEpsg.Should().Be(3857);
        discovery.ProjBbox.Should().Equal(0.0, 0.0, 64000.0, 64000.0);
        discovery.AssetRoles.Should().Equal("data", "geozarr");
        discovery.StacExtensions.Should().Contain(GeoZarrDiscoveryMetadata.StacProjectionExtensionUri);
        discovery.ResolutionLevels.Select(static l => l.AssetPath).Should().Equal("0", "1", "2");
        discovery.ResolutionLevels.Select(static l => l.ResolutionX).Should().Equal(1000.0, 2000.0, 4000.0);
        discovery.TileMatrixSet.Should().NotBeNull();
        discovery.TileMatrixSet!.Crs.Should().Be("http://www.opengis.net/def/crs/EPSG/0/3857");
        discovery.TileMatrixSet.TileMatrices.Select(static m => m.AssetPath).Should().Equal("2", "1", "0");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAndPlan_SouthUpOverviewWithoutScale_PreservesAscendingYAxis()
    {
        var objects = BuildSouthUpOverviewWithoutScaleStore("geo/southup");

        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects),
            "bucket",
            "geo/southup");

        var levels = metadata.GeoZarr!.Multiscales!.Layout;
        levels[0].SpatialTransform.Should().Equal(1000.0, 0.0, 0.0, 0.0, 1000.0, 0.0);
        levels[1].SpatialTransform.Should().Equal(2000.0, 0.0, 0.0, 0.0, 2000.0, 0.0);

        var coarse = PlanFor16Px(metadata, new ZarrTileBounds(0, 0, 64000, 64000));
        coarse.MultiscaleAssetPath.Should().Be("1");
        coarse.YAxisAscending.Should().BeTrue();
    }

    private static Dictionary<string, byte[]> BuildSouthUpOverviewWithoutScaleStore(string root)
        => new(StringComparer.Ordinal)
        {
            [$"{root}/zarr.json"] = Encoding.UTF8.GetBytes("""
            {
              "zarr_format": 3,
              "node_type": "group",
              "attributes": {
                "proj:code": "EPSG:3857",
                "spatial:dimensions": ["y", "x"],
                "spatial:transform": [1000.0, 0.0, 0.0, 0.0, 1000.0, 0.0],
                "spatial:bbox": [0.0, 0.0, 64000.0, 64000.0],
                "spatial:shape": [64, 64],
                "multiscales": {
                  "layout": [
                    { "asset": "0" },
                    { "asset": "1", "derived_from": "0" }
                  ]
                }
              }
            }
            """),
            [$"{root}/0/zarr.json"] = BuildV3ArrayJson(64, 64),
            [$"{root}/1/zarr.json"] = BuildV3ArrayJson(32, 32),
        };

    private static byte[] BuildV3ArrayJson(int rows, int cols)
        => Encoding.UTF8.GetBytes($$"""
            {
              "zarr_format": 3,
              "node_type": "array",
              "shape": [{{rows}}, {{cols}}],
              "data_type": "float32",
              "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [{{rows}}, {{cols}}] } },
              "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } },
              "fill_value": "NaN",
              "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }],
              "dimension_names": ["y", "x"]
            }
            """);

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Plan_CoarsestFirstGroupPyramid_SelectsFinestWhenUnscaledAndResolutionAppropriateWhenScaled()
    {
        var spec = CreatePyramidSpec("geo/coarsest-first");
        var objects = BuildCoarsestFirstV2GroupPyramid(spec, "temperature");
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", spec.Root);

        metadata.PrimaryVariable.Should().Be("temperature");
        metadata.Arrays.Single(static a => a.Name == "temperature").RelativePath.Should().Be("r0/temperature");

        var native = PlanVariable(metadata, "temperature", (new ZarrTileBounds(0, 0, 64000, 64000), null));
        native.MultiscaleAssetPath.Should().Be("r0");
        native.Plan.Array.Name.Should().Be("temperature");
        native.Plan.Array.RelativePath.Should().Be("r0/temperature");

        var fine = PlanVariable(metadata, "temperature", (new ZarrTileBounds(0, 48000, 16000, 64000), 16));
        fine.MultiscaleAssetPath.Should().Be("r0");
        fine.Plan.Array.RelativePath.Should().Be("r0/temperature");

        var mid = PlanVariable(metadata, "temperature", (new ZarrTileBounds(0, 32000, 32000, 64000), 16));
        mid.MultiscaleAssetPath.Should().Be("r1");
        mid.Plan.Array.Name.Should().Be("r1/temperature");

        var coarse = PlanVariable(metadata, "temperature", (new ZarrTileBounds(0, 0, 64000, 64000), 16));
        coarse.MultiscaleAssetPath.Should().Be("r2");
        coarse.Plan.Array.Name.Should().Be("r2/temperature");

        var explicitOverview = PlanVariable(metadata, "r2/temperature", (new ZarrTileBounds(0, 0, 64000, 64000), null));
        explicitOverview.MultiscaleAssetPath.Should().Be("r2");
        explicitOverview.Plan.Array.Name.Should().Be("r2/temperature");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SelectForTarget_NonFinestLevelWithBareArrayName_DoesNotHijackLogicalVariable()
    {
        var extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 64000, YMax = 64000, Srid = 3857 };
        var coarseArray = new ZarrArrayMetadata(
            "temperature", ZarrFormatVersion.V2, "r2/temperature",
            [16, 16], [16, 16], "<f4", "C", null, double.NaN, ["y", "x"]);
        var fineArray = new ZarrArrayMetadata(
            "r0/temperature", ZarrFormatVersion.V2, "r0/temperature",
            [64, 64], [32, 32], "<f4", "C", null, double.NaN, ["y", "x"]);
        var metadata = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 3857, extent, [coarseArray, fineArray], "temperature", "x", "y", null)
        {
            GeoZarr = new GeoZarrConventionsMetadata
            {
                Spatial = new GeoZarrSpatialReference { ResolvedSrid = 3857, SpatialDimensions = ["y", "x"] },
                Multiscales = new GeoZarrMultiscales
                {
                    Layout =
                    [
                        new GeoZarrMultiscaleLevel { AssetPath = "r2", ResolutionX = 4000.0, ResolutionY = 4000.0, ArrayNames = ["temperature"] },
                        new GeoZarrMultiscaleLevel { AssetPath = "r0", ResolutionX = 1000.0, ResolutionY = 1000.0, ArrayNames = ["r0/temperature"] },
                    ],
                },
            },
        };

        var selected = GeoZarrMultiscaleResolver.SelectForTarget(metadata, new GeoZarrResolutionTarget
        {
            RequestedVariable = "temperature",
            Bounds = new ZarrTileBounds(0, 0, 64000, 64000),
        });

        selected.Should().NotBeNull();
        selected!.AssetPath.Should().Be("r0");
        selected.Array.RelativePath.Should().Be("r0/temperature");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Plan_ConsolidatedStoreWithCoordinateAndBoundsArrays_ResolvesDataArrayWhenVariableOmitted()
    {
        var objects = BuildConsolidatedStoreWithCoordinateAndBoundsArrays("geo/coords");
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(
            new InMemoryZarrRangeReader(objects), "bucket", "geo/coords");

        metadata.PrimaryVariable.Should().Be("temperature");
        var matrices = metadata.GeoZarr!.TileMatrixSet!.TileMatrices;
        matrices[0].Should().Match<GeoZarrTileMatrixDescriptor>(m =>
            m.AssetPath == "1" && m.TileWidth == 4 && m.TileHeight == 4 && m.MatrixWidth == 4 && m.MatrixHeight == 2);
        matrices[1].Should().Match<GeoZarrTileMatrixDescriptor>(m =>
            m.AssetPath == "0" && m.TileWidth == 8 && m.TileHeight == 8 && m.MatrixWidth == 4 && m.MatrixHeight == 2);

        var fullBounds = new ZarrTileBounds(-10.0, 40.0, 10.0, 60.0);

        var finest = PlanVariable(metadata, null, (fullBounds, null));
        finest.MultiscaleAssetPath.Should().Be("0");
        finest.Plan.Array.Name.Should().Be("temperature");

        var overview = PlanVariable(metadata, null, (fullBounds, 8));
        overview.MultiscaleAssetPath.Should().Be("1");
        overview.Plan.Array.Name.Should().Be("1/temperature");
    }

    private static Dictionary<string, byte[]> BuildConsolidatedStoreWithCoordinateAndBoundsArrays(string root)
    {
        const string json = """
        {
          "zarr_format": 3,
          "node_type": "group",
          "attributes": {
            "proj:code": "EPSG:4326",
            "spatial:bbox": [-10.0, 40.0, 10.0, 60.0],
            "multiscales": {
              "layout": [
                { "asset": "0" },
                { "asset": "1", "derived_from": "0", "transform": { "scale": [2.0, 2.0] } }
              ]
            }
          },
          "consolidated_metadata": {
            "must_understand": false,
            "kind": "inline",
            "metadata": {
              "0": { "zarr_format": 3, "node_type": "group", "attributes": { "spatial:dimensions": ["lat", "lon"] } },
              "0/lat": { "zarr_format": 3, "node_type": "array", "shape": [16], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [16] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat"] },
              "0/lat_bnds": { "zarr_format": 3, "node_type": "array", "shape": [16, 2], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [16, 2] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat", "bnds"] },
              "0/temperature": { "zarr_format": 3, "node_type": "array", "shape": [16, 32], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [8, 8] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat", "lon"] },
              "1": { "zarr_format": 3, "node_type": "group", "attributes": { "spatial:dimensions": ["lat", "lon"] } },
              "1/lat": { "zarr_format": 3, "node_type": "array", "shape": [8], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [8] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat"] },
              "1/lat_bnds": { "zarr_format": 3, "node_type": "array", "shape": [8, 2], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [8, 2] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat", "bnds"] },
              "1/temperature": { "zarr_format": 3, "node_type": "array", "shape": [8, 16], "data_type": "float32", "chunk_grid": { "name": "regular", "configuration": { "chunk_shape": [4, 4] } }, "chunk_key_encoding": { "name": "default", "configuration": { "separator": "/" } }, "fill_value": 0, "codecs": [{ "name": "bytes", "configuration": { "endian": "little" } }], "dimension_names": ["lat", "lon"] }
            }
          }
        }
        """;
        return new(System.StringComparer.Ordinal) { [$"{root}/zarr.json"] = Encoding.UTF8.GetBytes(json) };
    }

    private static ZarrTileSlicePlan PlanVariable(
        ZarrStoreMetadata metadata,
        string? variable,
        (ZarrTileBounds Bounds, int? TargetPixels) target)
    {
        var result = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Variable = variable,
            Bounds = target.Bounds,
            MaxOutputBytes = 4L * 1024L * 1024L,
            TargetPixelWidth = target.TargetPixels,
            TargetPixelHeight = target.TargetPixels,
        });
        result.Plan.Should().NotBeNull(result.Error);
        return result.Plan!;
    }

    private static Dictionary<string, byte[]> BuildCoarsestFirstV2GroupPyramid(
        GeoZarrFixtureSpec spec,
        string variableName)
    {
        var objects = GeoZarrFixtureBuilder.BuildV2MultiscaleGroupPyramid(spec, variableName);
        var layout = new List<object>(spec.LevelCount);
        for (var level = spec.LevelCount - 1; level >= 0; level--)
        {
            var factor = 1 << level;
            var rows = spec.BaseRows / factor;
            var cols = spec.BaseCols / factor;
            var resX = (spec.XMax - spec.XMin) / cols;
            var resY = (spec.YMax - spec.YMin) / rows;
            var asset = "r" + level.ToString(CultureInfo.InvariantCulture);

            layout.Add(new Dictionary<string, object> { ["asset"] = asset });
            objects[$"{spec.Root}/{asset}/.zattrs"] = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["variables"] = new[] { variableName },
                ["spatial:shape"] = new[] { rows, cols },
                ["spatial:transform"] = new[] { resX, 0.0, spec.XMin, 0.0, -resY, spec.YMax },
                ["spatial:bbox"] = new[] { spec.XMin, spec.YMin, spec.XMax, spec.YMax },
            });
        }

        objects[spec.Root + "/.zattrs"] = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["zarr_conventions"] = new object[]
            {
                new Dictionary<string, object> { ["uuid"] = GeoZarrConventionIds.ProjUuid, ["name"] = "proj" },
                new Dictionary<string, object> { ["uuid"] = GeoZarrConventionIds.SpatialUuid, ["name"] = "spatial" },
                new Dictionary<string, object> { ["uuid"] = GeoZarrConventionIds.MultiscalesUuid, ["name"] = "multiscales" },
            },
            ["proj:code"] = $"EPSG:{spec.Srid.ToString(CultureInfo.InvariantCulture)}",
            ["spatial:dimensions"] = new[] { "y", "x" },
            ["spatial:bbox"] = new[] { spec.XMin, spec.YMin, spec.XMax, spec.YMax },
            ["multiscales"] = new Dictionary<string, object> { ["layout"] = layout },
        });
        return objects;
    }
}
