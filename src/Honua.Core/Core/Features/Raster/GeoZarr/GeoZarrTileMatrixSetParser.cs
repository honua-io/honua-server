// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

internal static class GeoZarrTileMatrixSetParser
{
    public static GeoZarrTileMatrixSetDescriptor? ParseExplicit(JsonElement attributes, int expectedSrid)
    {
        if (!attributes.TryGetProperty("tile_matrix_set", out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                "GeoZarr tile_matrix_set attribute must be an object.");
        }

        var id = ReadRequiredString(element, "id");
        var title = GeoZarrMultiscalesParser.ReadOptionalString(element, "title", GeoZarrReasonCodes.InvalidTileMatrixSet);
        var crs = ReadRequiredString(element, "crs");
        ValidateCrsMatch(crs, expectedSrid);

        return new GeoZarrTileMatrixSetDescriptor
        {
            Id = id,
            Title = title,
            Crs = crs,
            OrderedAxes = ReadOrderedAxes(element),
            TileMatrices = ParseMatrices(element),
        };
    }

    private static void ValidateCrsMatch(string crs, int expectedSrid)
    {
        if (expectedSrid <= 0)
        {
            return;
        }

        var parsed = TryExtractSrid(crs);
        if (parsed > 0 && parsed != expectedSrid)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.ConflictingCrs,
                $"GeoZarr tile_matrix_set CRS '{crs}' conflicts with store EPSG:{expectedSrid}.");
        }
    }

    private static int TryExtractSrid(string crs)
    {
        if (crs.EndsWith("/CRS84", StringComparison.OrdinalIgnoreCase)
            || string.Equals(crs, "OGC:CRS84", StringComparison.OrdinalIgnoreCase))
        {
            return 4326;
        }

        const string epsgMarker = "/EPSG/0/";
        var idx = crs.LastIndexOf(epsgMarker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0
            && int.TryParse(crs.AsSpan(idx + epsgMarker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var uriSrid)
            && uriSrid > 0)
        {
            return uriSrid;
        }

        if (crs.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(crs.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var codeSrid)
            && codeSrid > 0)
        {
            return codeSrid;
        }

        return 0;
    }

    private static string[] ReadOrderedAxes(JsonElement element)
    {
        if (!element.TryGetProperty("orderedAxes", out var axesEl) || axesEl.ValueKind != JsonValueKind.Array)
        {
            return ["x", "y"];
        }

        if (axesEl.GetArrayLength() != 2)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                "GeoZarr tile_matrix_set orderedAxes must contain two axis names.");
        }

        var axes = new string[2];
        var index = 0;
        foreach (var item in axesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidTileMatrixSet,
                    "GeoZarr tile_matrix_set orderedAxes entries must be non-empty strings.");
            }

            axes[index++] = item.GetString()!.Trim();
        }

        return axes;
    }

    private static GeoZarrTileMatrixDescriptor[] ParseMatrices(JsonElement tmsElement)
    {
        if (!tmsElement.TryGetProperty("tileMatrices", out var listEl)
            || listEl.ValueKind != JsonValueKind.Array
            || listEl.GetArrayLength() is 0 or > GeoZarrMultiscalesParser.MaxMultiscaleLevels)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                "GeoZarr tile_matrix_set requires a bounded non-empty tileMatrices array.");
        }

        var result = new GeoZarrTileMatrixDescriptor[listEl.GetArrayLength()];
        var index = 0;
        foreach (var entry in listEl.EnumerateArray())
        {
            result[index++] = ParseMatrix(entry);
        }

        return result;
    }

    private static GeoZarrTileMatrixDescriptor ParseMatrix(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                "Each GeoZarr tileMatrix entry must be an object.");
        }

        var id = ReadRequiredString(entry, "id");
        var assetPath = GeoZarrMultiscalesParser.ReadOptionalSafeAssetPath(entry, "asset") ?? id;
        return new GeoZarrTileMatrixDescriptor
        {
            Id = id,
            AssetPath = GeoZarrMultiscalesParser.ValidateSafeAssetPath(assetPath),
            ScaleDenominator = ReadPositiveDouble(entry, "scaleDenominator"),
            CellSize = ReadPositiveDouble(entry, "cellSize"),
            PointOfOrigin = ReadOrigin(entry),
            TileWidth = ReadPositiveInt(entry, "tileWidth"),
            TileHeight = ReadPositiveInt(entry, "tileHeight"),
            MatrixWidth = ReadPositiveLong(entry, "matrixWidth"),
            MatrixHeight = ReadPositiveLong(entry, "matrixHeight"),
        };
    }

    private static string ReadRequiredString(JsonElement obj, string property)
        => GeoZarrMultiscalesParser.ReadOptionalString(obj, property, GeoZarrReasonCodes.InvalidTileMatrixSet)
            ?? throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                $"GeoZarr tile_matrix_set is missing required string '{property}'.");

    private static double ReadPositiveDouble(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el)
            || el.ValueKind != JsonValueKind.Number
            || !el.TryGetDouble(out var value)
            || !double.IsFinite(value)
            || value <= 0.0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                $"GeoZarr tileMatrix '{property}' must be a positive finite number.");
        }

        return value;
    }

    private static int ReadPositiveInt(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el)
            || el.ValueKind != JsonValueKind.Number
            || !el.TryGetInt32(out var value)
            || value <= 0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                $"GeoZarr tileMatrix '{property}' must be a positive integer.");
        }

        return value;
    }

    private static long ReadPositiveLong(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el)
            || el.ValueKind != JsonValueKind.Number
            || !el.TryGetInt64(out var value)
            || value <= 0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                $"GeoZarr tileMatrix '{property}' must be a positive integer.");
        }

        return value;
    }

    private static double[] ReadOrigin(JsonElement obj)
    {
        if (!obj.TryGetProperty("pointOfOrigin", out var el)
            || el.ValueKind != JsonValueKind.Array
            || el.GetArrayLength() != 2)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidTileMatrixSet,
                "GeoZarr tileMatrix 'pointOfOrigin' must be a 2-element numeric array.");
        }

        var origin = new double[2];
        var i = 0;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number
                || !item.TryGetDouble(out var value)
                || !double.IsFinite(value))
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidTileMatrixSet,
                    "GeoZarr tileMatrix 'pointOfOrigin' entries must be finite numbers.");
            }

            origin[i++] = value;
        }

        return origin;
    }
}
