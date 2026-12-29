// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalRasterIngestJobExecutor
{
    private readonly record struct ParsedIngestResult(IngestInputs? Inputs, string? Error);

    private readonly record struct ParsedOptionalInt(int? Value, string? Error);

    private readonly record struct ParsedOptionalDouble(double? Value, string? Error);

    private readonly record struct ParsedSidecarsResult(string? WorldFile, string? PrjFile, string? Error);

    private static ParsedIngestResult ParseIngestInputs(
        IReadOnlyDictionary<string, string> parameters,
        GdalWorkerOptions opts)
    {
        if (!GdalJobInputReader.TryGetRasterInput(parameters, "source", opts, out var source, out var error))
        {
            return new(null, error);
        }

        var srid = ParseOptionalSrid(parameters);
        if (srid.Error is not null)
        {
            return new(null, srid.Error);
        }

        var noData = ParseOptionalNoData(parameters);
        if (noData.Error is not null)
        {
            return new(null, noData.Error);
        }

        var sidecars = ParseOptionalSidecars(parameters);
        if (sidecars.Error is not null)
        {
            return new(null, sidecars.Error);
        }

        return new(new IngestInputs
        {
            Source = source,
            Srid = srid.Value,
            NoData = noData.Value,
            WorldFileContent = sidecars.WorldFile,
            PrjFileContent = sidecars.PrjFile,
        }, null);
    }

    private static ParsedOptionalInt ParseOptionalSrid(IReadOnlyDictionary<string, string> parameters)
    {
        if (!GdalJobInputReader.TryGetInput(parameters, "srid", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return new(null, null);
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
        {
            return new(null, "'srid' must be a positive EPSG integer.");
        }

        return new(parsed, null);
    }

    private static ParsedOptionalDouble ParseOptionalNoData(IReadOnlyDictionary<string, string> parameters)
    {
        if (!GdalJobInputReader.TryGetInput(parameters, "noData", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return new(null, null);
        }

        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || !double.IsFinite(parsed))
        {
            return new(null, "'noData' must be a finite numeric value.");
        }

        return new(parsed, null);
    }

    private static ParsedSidecarsResult ParseOptionalSidecars(IReadOnlyDictionary<string, string> parameters)
    {
        var worldFile = GdalJobInputReader.TryGetInput(parameters, "worldFileContent", out var rawWorld) && !string.IsNullOrWhiteSpace(rawWorld)
            ? rawWorld : null;
        var prjFile = GdalJobInputReader.TryGetInput(parameters, "prjFileContent", out var rawPrj) && !string.IsNullOrWhiteSpace(rawPrj)
            ? rawPrj : null;

        if (worldFile is not null && Encoding.UTF8.GetByteCount(worldFile) > StagedRasterImportConstants.MaxSidecarBytes)
        {
            return new(null, null, "'worldFileContent' exceeds the 64 KiB limit.");
        }

        if (prjFile is not null && Encoding.UTF8.GetByteCount(prjFile) > StagedRasterImportConstants.MaxSidecarBytes)
        {
            return new(null, null, "'prjFileContent' exceeds the 64 KiB limit.");
        }

        if (worldFile is not null && ValidateWorldFile(worldFile) is { } worldError)
        {
            return new(null, null, worldError);
        }

        return new(worldFile, prjFile, null);
    }

    private static string? ValidateWorldFile(string content)
    {
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 6)
        {
            return "'worldFileContent' must contain 6 numeric lines.";
        }

        for (var i = 0; i < 6; i++)
        {
            if (!double.TryParse(lines[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value))
            {
                return "'worldFileContent' must contain 6 finite numbers.";
            }
        }

        return null;
    }

    private static string? ValidateProbeMetadata(string? gdalInfoJson, IngestInputs inputs)
    {
        if (string.IsNullOrWhiteSpace(gdalInfoJson))
        {
            return "gdalinfo returned empty metadata for the staged raster.";
        }

        using var document = JsonDocument.Parse(gdalInfoJson);
        var root = document.RootElement;
        if (!HasValidGeoTransform(root))
        {
            return "source raster does not declare a valid non-zero affine geotransform; provide a georeferenced GeoTIFF or world file.";
        }

        var hasCrs = inputs.Srid.HasValue
            || !string.IsNullOrWhiteSpace(inputs.PrjFileContent)
            || HasCoordinateSystem(root);
        if (!hasCrs)
        {
            return "source raster does not declare a CRS; embed a CRS in the GeoTIFF or supply 'srid' / 'prjFileContent'.";
        }

        return null;
    }

    private static bool HasValidGeoTransform(JsonElement root)
    {
        if (!root.TryGetProperty("geoTransform", out var gt)
            || gt.ValueKind != JsonValueKind.Array
            || gt.GetArrayLength() < 6)
        {
            return false;
        }

        var values = new double[6];
        for (var i = 0; i < 6; i++)
        {
            if (gt[i].ValueKind != JsonValueKind.Number || !gt[i].TryGetDouble(out values[i]) || !double.IsFinite(values[i]))
            {
                return false;
            }
        }

        var det = (values[1] * values[5]) - (values[2] * values[4]);
        return double.IsFinite(det) && Math.Abs(det) > 1e-18;
    }

    private static bool HasCoordinateSystem(JsonElement root)
        => root.TryGetProperty("coordinateSystem", out var cs)
            && cs.ValueKind == JsonValueKind.Object
            && cs.TryGetProperty("wkt", out var wkt)
            && wkt.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(wkt.GetString());
}
