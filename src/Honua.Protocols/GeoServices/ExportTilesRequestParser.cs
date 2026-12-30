// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;

namespace Honua.Protocols.GeoServices;

internal enum ExportTilesFormatMode
{
    Export,
    Estimate
}

internal readonly record struct ExportTilesPackageResult
{
    public required bool TilePackage { get; init; }
    public required string StorageFormat { get; init; }
    public required string ContentType { get; init; }
    public string? Error { get; init; }
}

internal static class ExportTilesRequestParser
{
    internal const string CompactV2StorageMode = "esriMapCacheStorageModeCompactV2";

    internal static bool IsCompactV2Requested(string? storageFormatType, string? storageFormat)
        => string.Equals(storageFormatType?.Trim(), CompactV2StorageMode, StringComparison.OrdinalIgnoreCase)
            || IsCompactStorageFormat(storageFormat);

    // A durable export packages a compact cache whatever storageFormat says, so its estimate names that package.
    internal static string? ResolveDurableEstimateStorageFormat(string? storageFormatType, string? storageFormat)
        => IsCompactV2Requested(storageFormatType, storageFormat) && !IsCompactStorageFormat(storageFormat)
            ? "tpkx"
            : storageFormat;

    private static bool IsCompactStorageFormat(string? storageFormat)
        => storageFormat?.Trim().ToLowerInvariant() is "tpkx" or "compact" or "compactv2";

    internal static string? ValidateExportBy(string? exportByValue)
    {
        if (string.IsNullOrWhiteSpace(exportByValue))
        {
            return null;
        }

        if (string.Equals(exportByValue.Trim(), "levelId", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return $"exportBy '{exportByValue}' is not supported. Use levelId.";
    }

    internal static ExportTilesPackageResult ResolveExportTilesPackage(
        string? tilePackageValue,
        string? storageFormatValue,
        ExportTilesFormatMode mode)
    {
        var tilePackage = !string.IsNullOrWhiteSpace(tilePackageValue)
            && bool.TryParse(tilePackageValue.Trim(), out var parsedFlag)
            && parsedFlag;

        if (string.IsNullOrWhiteSpace(storageFormatValue))
        {
            return tilePackage ? TpkResult : ZipResult;
        }

        var normalized = storageFormatValue.Trim().ToLowerInvariant();
        return normalized switch
        {
            "tpk" or "esritpk" or "exploded" => TpkResult,
            "zip" or "" => tilePackage ? TpkResult : ZipResult,
            "tpkx" or "compact" or "compactv2" when mode == ExportTilesFormatMode.Estimate
                => new() { TilePackage = true, StorageFormat = normalized, ContentType = "application/octet-stream" },
            "tpkx" or "compact" or "compactv2"
                => new()
                {
                    TilePackage = tilePackage,
                    StorageFormat = "zip",
                    ContentType = "application/zip",
                    Error = "storageFormat 'tpkx'/'compact' (Esri compact bundle cache) is not supported. Use storageFormat=tpk for an exploded tile package or storageFormat=zip for a flat archive."
                },
            _ => new()
            {
                TilePackage = tilePackage,
                StorageFormat = "zip",
                ContentType = "application/zip",
                Error = $"storageFormat '{storageFormatValue}' is not supported. Use tpk or zip."
            }
        };
    }

    private static ExportTilesPackageResult TpkResult => new()
    {
        TilePackage = true,
        StorageFormat = "tpk",
        ContentType = "application/octet-stream"
    };

    private static ExportTilesPackageResult ZipResult => new()
    {
        TilePackage = false,
        StorageFormat = "zip",
        ContentType = "application/zip"
    };

    internal static bool TryParseExportTileLevels(
        string? levelsValue,
        string? minZoomValue,
        string? maxZoomValue,
        TileLimits limits,
        out int[] levels,
        out int minZoom,
        out int maxZoom,
        out string? error)
    {
        levels = [];
        minZoom = limits.MinTileZoom;
        maxZoom = limits.MinTileZoom;
        error = null;

        var parsed = new SortedSet<int>();
        if (!string.IsNullOrWhiteSpace(levelsValue))
        {
            foreach (var rangeParts in levelsValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(token => token.Split('-', StringSplitOptions.TrimEntries)))
            {
                if (rangeParts.Length == 1)
                {
                    if (!TryAddExportTilesLevel(rangeParts[0], limits, parsed, out error))
                    {
                        return false;
                    }
                }
                else if (rangeParts.Length == 2)
                {
                    if (!int.TryParse(rangeParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ||
                        !int.TryParse(rangeParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var end) ||
                        start > end)
                    {
                        error = "Invalid levels range.";
                        return false;
                    }

                    for (var level = start; level <= end; level++)
                    {
                        if (!TryAddExportTilesLevel(level.ToString(CultureInfo.InvariantCulture), limits, parsed, out error))
                        {
                            return false;
                        }
                    }
                }
                else
                {
                    error = "Invalid levels parameter.";
                    return false;
                }
            }
        }

        if (parsed.Count == 0)
        {
            if (!TryParseOptionalZoom(minZoomValue, limits.MinTileZoom, limits, out minZoom, out error) ||
                !TryParseOptionalZoom(maxZoomValue, minZoom, limits, out maxZoom, out error))
            {
                return false;
            }

            if (minZoom > maxZoom)
            {
                error = "minZoom must be less than or equal to maxZoom.";
                return false;
            }

            for (var level = minZoom; level <= maxZoom; level++)
            {
                parsed.Add(level);
            }
        }

        levels = [.. parsed];
        minZoom = levels[0];
        maxZoom = levels[^1];
        return true;
    }

    private static bool TryAddExportTilesLevel(
        string value,
        TileLimits limits,
        SortedSet<int> levels,
        out string? error)
    {
        error = null;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level))
        {
            error = "Invalid levels parameter.";
            return false;
        }

        if (level < limits.MinTileZoom || level > limits.MaxTileZoom)
        {
            error = $"Tile level {level} is outside supported range ({limits.MinTileZoom}-{limits.MaxTileZoom}).";
            return false;
        }

        levels.Add(level);
        return true;
    }

    private static bool TryParseOptionalZoom(
        string? value,
        int defaultValue,
        TileLimits limits,
        out int zoom,
        out string? error)
    {
        zoom = defaultValue;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out zoom))
        {
            error = "Invalid zoom parameter.";
            return false;
        }

        if (zoom < limits.MinTileZoom || zoom > limits.MaxTileZoom)
        {
            error = $"Zoom level {zoom} is outside supported range ({limits.MinTileZoom}-{limits.MaxTileZoom}).";
            return false;
        }

        return true;
    }
}
