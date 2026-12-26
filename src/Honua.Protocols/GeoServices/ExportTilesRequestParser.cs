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

internal readonly record struct ExportTilesPackageResult(
    bool TilePackage,
    string StorageFormat,
    string ContentType,
    string? Error);

internal static class ExportTilesRequestParser
{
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
            return ZipOrTpkResult(tilePackage);
        }

        var normalized = storageFormatValue.Trim().ToLowerInvariant();
        return normalized switch
        {
            "tpk" or "esritpk" or "exploded" => new(true, "tpk", "application/octet-stream", null),
            "zip" or "" => ZipOrTpkResult(tilePackage),
            "tpkx" or "compact" or "compactv2" when mode == ExportTilesFormatMode.Estimate
                => new(true, normalized, "application/octet-stream", null),
            "tpkx" or "compact" or "compactv2"
                => new(tilePackage, "zip", "application/zip",
                    "storageFormat 'tpkx'/'compact' (Esri compact bundle cache) is not supported. Use storageFormat=tpk for an exploded tile package or storageFormat=zip for a flat archive."),
            _ => new(tilePackage, "zip", "application/zip",
                $"storageFormat '{storageFormatValue}' is not supported. Use tpk or zip.")
        };
    }

    private static ExportTilesPackageResult ZipOrTpkResult(bool tilePackage)
        => tilePackage
            ? new(true, "tpk", "application/octet-stream", null)
            : new(false, "zip", "application/zip", null);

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
