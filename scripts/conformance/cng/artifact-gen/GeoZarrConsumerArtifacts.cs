// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text.Json.Nodes;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.GeoZarr;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Cng.ArtifactGen;

internal static class GeoZarrConsumerArtifacts
{
    private const string Bucket = "cng-conformance";
    internal const string PositiveRootKey = "geozarr-multiscale-v1.zarr";

    private static readonly (string Name, string RootKey, string ExpectedCode)[] NegativeFixtures =
    [
        ("unknown-convention", "geozarr-negative-unknown-convention.zarr", GeoZarrReasonCodes.UnsupportedConvention),
        ("crs-conflict", "geozarr-negative-crs-conflict.zarr", GeoZarrReasonCodes.ConflictingCrs),
        ("path-traversal", "geozarr-negative-path-traversal.zarr", GeoZarrReasonCodes.UnsafeAssetPath),
        ("singular-transform", "geozarr-negative-singular-transform.zarr", GeoZarrReasonCodes.InvalidTransform),
    ];

    internal static async Task<JsonObject> GenerateAsync(string fixtureDirectory)
    {
        var positive = await ExercisePositiveFixtureAsync(fixtureDirectory).ConfigureAwait(false);
        var negatives = await ExerciseNegativeFixturesAsync(fixtureDirectory).ConfigureAwait(false);

        return new JsonObject
        {
            ["schema"] = "honua-geozarr-consumer-evidence/v1",
            ["producer"] = "ZarrMetadataExtractor + GeoZarrMetadataParser + GeoZarrMultiscaleResolver + ZarrTileSlicePlanner + ZarrSubsetReader",
            ["positive"] = positive,
            ["negative_rejections"] = negatives,
        };
    }

    private static async Task<JsonObject> ExercisePositiveFixtureAsync(string fixtureDirectory)
    {
        var counters = new TransferCounters();
        var origin = new LocalRangeHttpOrigin(fixtureDirectory, counters);
        await using (origin.ConfigureAwait(false))
        {
            using var client = new HttpClient { BaseAddress = origin.BaseAddress };
            var reader = new HttpRangeCloudReader(client);
            return await BuildPositiveEvidenceAsync(reader, counters).ConfigureAwait(false);
        }
    }

    private static async Task<JsonObject> BuildPositiveEvidenceAsync(
        HttpRangeCloudReader reader,
        TransferCounters counters)
    {
        var store = await new ZarrMetadataExtractor()
            .ReadMetadataAsync(reader, Bucket, PositiveRootKey)
            .ConfigureAwait(false);
        var geoZarr = store.GeoZarr
            ?? throw new InvalidDataException("GeoZarr metadata was not parsed for the positive multiscale fixture.");

        var subset = await ReadBaseSubsetAsync(reader, store).ConfigureAwait(false);
        var tileSelection = await RunTileSelectionsAsync((reader, store, counters)).ConfigureAwait(false);
        var discovery = GeoZarrDiscoveryProjection.Project(store)
            ?? throw new InvalidDataException("GeoZarr discovery projection returned null.");

        return new JsonObject
        {
            ["source_artifact"] = PositiveRootKey,
            ["zarr_format"] = (int)store.ZarrFormat,
            ["core_subset"] = subset,
            ["spatial"] = BuildSpatialJson(geoZarr.Spatial),
            ["multiscales"] = BuildMultiscalesJson(geoZarr.Multiscales),
            ["tile_matrix_set"] = BuildTileMatrixSetJson(geoZarr.TileMatrixSet),
            ["tile_selection"] = tileSelection,
            ["discovery"] = BuildDiscoveryJson(discovery),
            ["observed_transfer"] = BuildTransferJson(counters),
        };
    }

    private static async Task<JsonObject> RunTileSelectionsAsync(
        (HttpRangeCloudReader Reader, ZarrStoreMetadata Store, TransferCounters Counters) context)
    {
        var extent = context.Store.Extent;
        var coarseTile = await ExecuteTileSelectionAsync(
                context,
                new ZarrTileBounds(extent.XMin, extent.YMin, extent.XMax, extent.YMax))
            .ConfigureAwait(false);
        var fineBounds = new ZarrTileBounds(
            extent.XMin,
            extent.YMax - ((extent.YMax - extent.YMin) / 4.0),
            extent.XMin + ((extent.XMax - extent.XMin) / 4.0),
            extent.YMax);
        var fineTile = await ExecuteTileSelectionAsync(context, fineBounds).ConfigureAwait(false);

        return new JsonObject
        {
            ["coarse"] = coarseTile,
            ["fine"] = fineTile,
        };
    }

    private static async Task<JsonObject> ReadBaseSubsetAsync(HttpRangeCloudReader reader, ZarrStoreMetadata store)
    {
        var subset = await new ZarrSubsetReader()
            .ReadSubsetAsync(new ZarrSubsetReadParameters
            {
                Reader = reader,
                Bucket = Bucket,
                RootPath = PositiveRootKey,
                Metadata = store,
                Request = new ZarrSubsetRequest { Variable = "0", Start = [2, 3], Stop = [6, 7] },
            })
            .ConfigureAwait(false);

        return new JsonObject
        {
            ["variable"] = subset.Variable,
            ["shape"] = ToIntArray(subset.Shape),
            ["data_type"] = subset.DataType,
            ["values"] = ToDoubleArray(DecodeFloat32(subset.Data)),
        };
    }

    private static async Task<JsonObject> ExecuteTileSelectionAsync(
        (HttpRangeCloudReader Reader, ZarrStoreMetadata Store, TransferCounters Counters) context,
        ZarrTileBounds bounds)
    {
        var (reader, store, counters) = context;
        var beforeLevel0 = counters.DistinctChunkObjects($"{PositiveRootKey}/0/");
        var beforeLevel2 = counters.DistinctChunkObjects($"{PositiveRootKey}/2/");
        var slice = PlanTileSlice(store, bounds);

        var subset = await new ZarrSubsetReader()
            .ReadSubsetAsync(new ZarrSubsetReadParameters
            {
                Reader = reader,
                Bucket = Bucket,
                RootPath = PositiveRootKey,
                Metadata = store,
                Request = slice.Plan.Request,
            })
            .ConfigureAwait(false);

        return new JsonObject
        {
            ["selected_asset"] = slice.MultiscaleAssetPath,
            ["selected_array"] = slice.Plan.Array.Name,
            ["shape"] = ToIntArray(subset.Shape),
            ["cell_width"] = slice.CellWidth,
            ["cell_height"] = slice.CellHeight,
            ["level0_chunks_delta"] = counters.DistinctChunkObjects($"{PositiveRootKey}/0/") - beforeLevel0,
            ["level2_chunks_delta"] = counters.DistinctChunkObjects($"{PositiveRootKey}/2/") - beforeLevel2,
            ["sample_values"] = ToDoubleArray(DecodeFloat32(subset.Data).Take(4)),
        };
    }

    private static ZarrTileSlicePlan PlanTileSlice(ZarrStoreMetadata store, ZarrTileBounds bounds)
    {
        var planned = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = store,
            Variable = null,
            Bounds = bounds,
            MaxOutputBytes = 4L * 1024L * 1024L,
            TargetPixelWidth = 16,
            TargetPixelHeight = 16,
        });
        return planned.Plan ?? throw new InvalidDataException($"GeoZarr tile planning failed: {planned.Error}");
    }

    private static async Task<JsonArray> ExerciseNegativeFixturesAsync(string fixtureDirectory)
    {
        var results = new JsonArray();
        foreach (var (name, rootKey, expectedCode) in NegativeFixtures)
        {
            var counters = new TransferCounters();
            var origin = new LocalRangeHttpOrigin(fixtureDirectory, counters);
            await using (origin.ConfigureAwait(false))
            {
                using var client = new HttpClient { BaseAddress = origin.BaseAddress };
                var reader = new HttpRangeCloudReader(client);
                var entry = await ProbeNegativeFixtureAsync(reader, (name, rootKey, expectedCode)).ConfigureAwait(false);
                results.Add(entry);
            }
        }

        return results;
    }

    private static async Task<JsonObject> ProbeNegativeFixtureAsync(
        HttpRangeCloudReader reader,
        (string Name, string RootKey, string ExpectedCode) fixture)
    {
        var (name, rootKey, expectedCode) = fixture;
        try
        {
            _ = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, Bucket, rootKey).ConfigureAwait(false);
            return new JsonObject
            {
                ["name"] = name,
                ["root_key"] = rootKey,
                ["expected_code"] = expectedCode,
                ["rejected"] = false,
                ["reason_code"] = null,
            };
        }
        catch (InvalidDataException ex)
        {
            var code = ex.Data[ZarrSupportMatrix.ReasonCodeKey]?.ToString();
            return new JsonObject
            {
                ["name"] = name,
                ["root_key"] = rootKey,
                ["expected_code"] = expectedCode,
                ["rejected"] = true,
                ["reason_code"] = code,
            };
        }
    }

    private static JsonObject BuildSpatialJson(GeoZarrSpatialReference spatial)
        => new()
        {
            ["proj_code"] = spatial.ProjCode,
            ["resolved_srid"] = spatial.ResolvedSrid,
            ["spatial_dimensions"] = ToStringArray(spatial.SpatialDimensions),
            ["affine_transform"] = spatial.AffineTransform is null ? null : ToDoubleArray(spatial.AffineTransform),
            ["spatial_bbox"] = spatial.SpatialBbox is null ? null : ToDoubleArray(spatial.SpatialBbox),
            ["spatial_shape"] = spatial.SpatialShape is null ? null : ToIntArray(spatial.SpatialShape),
            ["registration"] = spatial.Registration,
        };

    private static JsonObject? BuildMultiscalesJson(GeoZarrMultiscales? multiscales)
    {
        if (multiscales is null)
        {
            return null;
        }

        var layout = new JsonArray();
        foreach (var level in multiscales.Layout)
        {
            layout.Add(new JsonObject
            {
                ["asset"] = level.AssetPath,
                ["derived_from"] = level.DerivedFrom,
                ["resampling_method"] = level.ResamplingMethod,
                ["shape"] = level.SpatialShape is null ? null : ToIntArray(level.SpatialShape),
                ["resolution_x"] = level.ResolutionX,
                ["resolution_y"] = level.ResolutionY,
            });
        }

        return new JsonObject
        {
            ["resampling_method"] = multiscales.ResamplingMethod,
            ["tile_matrix_set_id"] = multiscales.TileMatrixSetId,
            ["layout"] = layout,
        };
    }

    private static JsonObject? BuildTileMatrixSetJson(GeoZarrTileMatrixSetDescriptor? tms)
    {
        if (tms is null)
        {
            return null;
        }

        var matrices = new JsonArray();
        foreach (var matrix in tms.TileMatrices)
        {
            matrices.Add(new JsonObject
            {
                ["id"] = matrix.Id,
                ["asset"] = matrix.AssetPath,
                ["scale_denominator"] = matrix.ScaleDenominator,
                ["cell_size"] = matrix.CellSize,
                ["point_of_origin"] = ToDoubleArray(matrix.PointOfOrigin),
                ["tile_width"] = matrix.TileWidth,
                ["tile_height"] = matrix.TileHeight,
                ["matrix_width"] = matrix.MatrixWidth,
                ["matrix_height"] = matrix.MatrixHeight,
            });
        }

        return new JsonObject
        {
            ["id"] = tms.Id,
            ["crs"] = tms.Crs,
            ["ordered_axes"] = ToStringArray(tms.OrderedAxes),
            ["tile_matrices"] = matrices,
        };
    }

    private static JsonObject BuildDiscoveryJson(GeoZarrDiscoveryMetadata discovery)
    {
        var levels = new JsonArray();
        foreach (var level in discovery.ResolutionLevels)
        {
            levels.Add(new JsonObject
            {
                ["asset"] = level.AssetPath,
                ["resolution_x"] = level.ResolutionX,
                ["resolution_y"] = level.ResolutionY,
                ["shape"] = level.Shape is null ? null : ToIntArray(level.Shape),
            });
        }

        return new JsonObject
        {
            ["proj_code"] = discovery.ProjCode,
            ["proj_epsg"] = discovery.ProjEpsg,
            ["proj_transform"] = discovery.ProjTransform is null ? null : ToDoubleArray(discovery.ProjTransform),
            ["proj_bbox"] = ToDoubleArray(discovery.ProjBbox),
            ["asset_roles"] = ToStringArray(discovery.AssetRoles),
            ["stac_extensions"] = ToStringArray(discovery.StacExtensions),
            ["resolution_levels"] = levels,
        };
    }

    private static JsonObject BuildTransferJson(TransferCounters counters)
    {
        var node = new JsonObject();
        foreach (var (key, value) in counters.ToEvidence())
        {
            node[key] = value switch
            {
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                _ => JsonValue.Create(value.ToString()),
            };
        }

        return node;
    }

    private static double[] DecodeFloat32(byte[] data)
    {
        var values = new double[data.Length / sizeof(float)];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(i * sizeof(float), sizeof(float)));
        }

        return values;
    }

    private static JsonArray ToIntArray(IEnumerable<int> values)
    {
        var array = new JsonArray();
        foreach (var v in values)
        {
            array.Add(v);
        }

        return array;
    }

    private static JsonArray ToDoubleArray(IEnumerable<double> values)
    {
        var array = new JsonArray();
        foreach (var v in values)
        {
            array.Add(v);
        }

        return array;
    }

    private static JsonArray ToStringArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var v in values)
        {
            array.Add(v);
        }

        return array;
    }
}
