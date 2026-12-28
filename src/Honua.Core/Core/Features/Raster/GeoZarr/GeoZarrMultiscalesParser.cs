// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.GeoZarr;

internal static class GeoZarrMultiscalesParser
{
    public const int MaxMultiscaleLevels = 32;
    private const int MaxAssetPathLength = 512;

    public static bool IsSafeAssetPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxAssetPathLength)
        {
            return false;
        }

        if (value.StartsWith('/') || value.EndsWith('/')
            || value.Contains('\\', StringComparison.Ordinal)
            || value.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        if (value.Any(static ch => ch < 0x20 || ch == 0x7F))
        {
            return false;
        }

        foreach (var segment in value.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.Contains("..", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public static string ValidateSafeAssetPath(string? value)
    {
        if (!IsSafeAssetPath(value))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.UnsafeAssetPath,
                $"GeoZarr multiscale asset path '{value}' is invalid or escapes the store root.");
        }

        return value!;
    }

    public static string ResolveConfinedKey(string normalizedRoot, string assetPath)
    {
        var safeAsset = ValidateSafeAssetPath(assetPath);
        var joined = ZarrMetadataExtractor.JoinKey(normalizedRoot, safeAsset);
        if (!string.IsNullOrEmpty(normalizedRoot)
            && !joined.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.UnsafeAssetPath,
                $"GeoZarr asset path '{assetPath}' escapes store root '{normalizedRoot}'.");
        }

        return joined;
    }

    public static GeoZarrMultiscales? Parse(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("multiscales", out var element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                "GeoZarr multiscales attribute must be an object.");
        }

        var defaultResampling = ReadOptionalString(element, "resampling_method", GeoZarrReasonCodes.InvalidMultiscales);
        var tmsId = ReadOptionalString(element, "tile_matrix_set_id", GeoZarrReasonCodes.InvalidTileMatrixSet);
        var layout = ParseLayoutEntries(element, defaultResampling);
        ValidateLineage(layout);

        return new GeoZarrMultiscales
        {
            Layout = layout,
            ResamplingMethod = defaultResampling,
            TileMatrixSetId = tmsId,
        };
    }

    internal static string? ReadOptionalString(JsonElement obj, string property, string reasonCode)
    {
        if (!obj.TryGetProperty(property, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
        {
            throw ZarrSupportMatrix.Reject(reasonCode, $"GeoZarr property '{property}' must be a non-empty string.");
        }

        return el.GetString()!.Trim();
    }

    internal static string? ReadOptionalSafeAssetPath(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.UnsafeAssetPath,
                $"GeoZarr '{property}' must be a string path.");
        }

        return ValidateSafeAssetPath(el.GetString());
    }

    private static GeoZarrMultiscaleLevel[] ParseLayoutEntries(JsonElement multiscales, string? defaultResampling)
    {
        if (!multiscales.TryGetProperty("layout", out var layoutEl)
            || layoutEl.ValueKind != JsonValueKind.Array
            || layoutEl.GetArrayLength() == 0)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                "GeoZarr multiscales requires a non-empty layout array.");
        }

        var count = layoutEl.GetArrayLength();
        if (count > MaxMultiscaleLevels)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                $"GeoZarr multiscales layout has {count} levels, exceeding the maximum of {MaxMultiscaleLevels}.");
        }

        var levels = new GeoZarrMultiscaleLevel[count];
        var seenAssets = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var entry in layoutEl.EnumerateArray())
        {
            var level = ParseSingleLevel(entry, defaultResampling);
            if (!seenAssets.Add(level.AssetPath))
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidMultiscales,
                    $"GeoZarr multiscales layout duplicates asset '{level.AssetPath}'.");
            }

            levels[index++] = level;
        }

        return levels;
    }

    private static GeoZarrMultiscaleLevel ParseSingleLevel(JsonElement entry, string? defaultResampling)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                "Each GeoZarr multiscales layout entry must be an object.");
        }

        if (!entry.TryGetProperty("asset", out var assetEl) || assetEl.ValueKind != JsonValueKind.String)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                "Each GeoZarr multiscales layout entry requires a string asset path.");
        }

        var assetPath = ValidateSafeAssetPath(assetEl.GetString());
        var derivedFrom = ReadOptionalSafeAssetPath(entry, "derived_from");
        var resampling = ReadOptionalString(entry, "resampling_method", GeoZarrReasonCodes.InvalidMultiscales)
            ?? defaultResampling;
        var (scale, translation) = ParseLayoutTransform(entry);

        return new GeoZarrMultiscaleLevel
        {
            AssetPath = assetPath,
            DerivedFrom = derivedFrom,
            ResamplingMethod = resampling,
            Scale = scale,
            Translation = translation,
            SpatialShape = GeoZarrSpatialParser.ReadOptionalShape(entry),
            SpatialTransform = GeoZarrSpatialParser.ReadOptionalTransform(entry),
            SpatialBbox = GeoZarrSpatialParser.ReadOptionalBbox(entry),
        };
    }

    private static (double[]? Scale, double[]? Translation) ParseLayoutTransform(JsonElement entry)
    {
        if (!entry.TryGetProperty("transform", out var transformEl))
        {
            return (null, null);
        }

        if (transformEl.ValueKind != JsonValueKind.Object)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                "GeoZarr multiscales layout transform must be an object.");
        }

        var scale = ReadOptionalVector(transformEl, "scale", VectorRule.PositiveFinite);
        var translation = ReadOptionalVector(transformEl, "translation", VectorRule.Finite);
        if (scale is not null && translation is not null && scale.Length != translation.Length)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                "GeoZarr multiscales transform scale and translation must have matching lengths.");
        }

        return (scale, translation);
    }

    private enum VectorRule
    {
        Finite,
        PositiveFinite,
    }

    private static double[]? ReadOptionalVector(JsonElement obj, string property, VectorRule rule)
    {
        if (!obj.TryGetProperty(property, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() is < 1 or > 8)
        {
            throw ZarrSupportMatrix.Reject(
                GeoZarrReasonCodes.InvalidMultiscales,
                $"GeoZarr multiscales transform '{property}' must be a bounded numeric array.");
        }

        var result = new double[el.GetArrayLength()];
        var i = 0;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number
                || !item.TryGetDouble(out var value)
                || !double.IsFinite(value)
                || (rule == VectorRule.PositiveFinite && value <= 0.0))
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidMultiscales,
                    $"GeoZarr multiscales transform '{property}' contains an invalid entry.");
            }

            result[i++] = value;
        }

        return result;
    }

    private static void ValidateLineage(GeoZarrMultiscaleLevel[] levels)
    {
        var byAsset = levels.ToDictionary(static level => level.AssetPath, StringComparer.Ordinal);
        foreach (var level in levels)
        {
            if (level.DerivedFrom is null)
            {
                continue;
            }

            ValidateSingleLineage(level, byAsset);
        }
    }

    private static void ValidateSingleLineage(
        GeoZarrMultiscaleLevel level,
        Dictionary<string, GeoZarrMultiscaleLevel> byAsset)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { level.AssetPath };
        var cursor = level.DerivedFrom;
        while (cursor is not null)
        {
            if (!byAsset.TryGetValue(cursor, out var parent))
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidMultiscales,
                    $"GeoZarr multiscale asset '{level.AssetPath}' references unknown derived_from '{cursor}'.");
            }

            if (!visited.Add(cursor))
            {
                throw ZarrSupportMatrix.Reject(
                    GeoZarrReasonCodes.InvalidMultiscales,
                    $"GeoZarr multiscale derived_from chain contains a cycle involving '{cursor}'.");
            }

            cursor = parent.DerivedFrom;
        }
    }
}
