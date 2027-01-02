// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Multidimensional.Services;

namespace Honua.Core.Features.Raster.ZarrParser;

// Where a Zarr v2 store lives and its consolidated metadata, if it has one.
internal sealed record ZarrCfScan(ICloudRangeReader Reader, string Bucket, string RootPath)
{
    public JsonDocument? Consolidated { get; init; }

    public int RootSrid { get; init; }

    public ZarrStoreMetadata Metadata { get; init; } = null!;
}

// Georeferences a CF-convention datacube (as written by GDAL, xarray or netCDF tools) that lacks
// complete Honua root georeferencing (CRS and extent): the data variable is the first multi-dimensional
// array that is not a coordinate variable, its axes come from the coordinate variables' CF attributes,
// the extent is the coordinate cell edges, and the CRS comes from GDAL's _CRS attribute, a declared
// root CRS, or the degree units.
internal static partial class ZarrCfGeoreferencing
{
    private const int GeographicSrid = 4326;
    private const double RegularGridTolerance = 1e-6;

    // Best effort: a horizontal coordinate array the subset reader cannot decode (blosc, big-endian, too
    // many chunks) leaves the store as it registered before, ungeoreferenced, rather than failing refresh.
    public static async Task<ZarrStoreMetadata> ApplyAsync(ZarrCfScan location, ZarrStoreMetadata metadata, CancellationToken cancellationToken)
    {
        var scan = location with { Metadata = metadata };
        try
        {
            return await GeoreferenceAsync(scan, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUndecodableArray(ex))
        {
            return metadata;
        }
    }

    private static bool IsUndecodableArray(Exception exception)
        => exception is InvalidOperationException or InvalidDataException or ArgumentException
            or OverflowException or NotSupportedException;

    private static async Task<ZarrStoreMetadata> GeoreferenceAsync(ZarrCfScan scan, CancellationToken cancellationToken)
    {
        var metadata = scan.Metadata;
        foreach (var candidate in PrimaryCandidates(metadata))
        {
            var axes = await ReadAxesAsync(scan, candidate, cancellationToken).ConfigureAwait(false);
            if (axes is { X: not null, Y: not null })
            {
                return await GeoreferenceGridAsync(scan, axes, cancellationToken).ConfigureAwait(false);
            }
        }

        return PrimaryCandidates(metadata).FirstOrDefault() is { } fallback
            ? metadata with { PrimaryVariable = fallback.Name }
            : metadata;
    }

    private static async Task<ZarrStoreMetadata> GeoreferenceGridAsync(
        ZarrCfScan scan, CfAxes axes, CancellationToken cancellationToken)
    {
        var (primary, x, y) = (axes.Primary, axes.X!, axes.Y!);
        var described = await WithTimeAxisAsync(
            scan, axes.T, scan.Metadata with { PrimaryVariable = primary.Name }, cancellationToken).ConfigureAwait(false);
        var xValues = await ReadValuesAsync(scan, x.Array, cancellationToken).ConfigureAwait(false);
        var yValues = await ReadValuesAsync(scan, y.Array, cancellationToken).ConfigureAwait(false);
        var srid = ResolveSrid(
            await ReadAttributesAsync(scan, primary.Name, cancellationToken).ConfigureAwait(false),
            scan.RootSrid,
            axes);
        if (srid == 0
            || CellEdges(xValues, ResolveRegularStep(xValues, x.Array.ServedDataType)) is not { } xEdges
            || CellEdges(yValues, ResolveRegularStep(yValues, y.Array.ServedDataType)) is not { } yEdges
            || !xEdges.Ascending)
        {
            return described;
        }

        return described with
        {
            Srid = srid,
            Extent = new() { XMin = xEdges.Min, YMin = yEdges.Min, XMax = xEdges.Max, YMax = yEdges.Max, Srid = srid },
            SpatialXDimension = x.Array.Name,
            SpatialYDimension = y.Array.Name,
            YAxisAscending = yEdges.Ascending,
        };
    }

    // The time axis is described even when the horizontal axes cannot be georeferenced, and one that
    // cannot be decoded is named without an extent, so it does not hide the data variable or the grid.
    private static async Task<ZarrStoreMetadata> WithTimeAxisAsync(
        ZarrCfScan scan, CfCoordinate? time, ZarrStoreMetadata described, CancellationToken cancellationToken)
    {
        var cfTemporal = time is null
            ? null
            : await ReadTemporalOrNullAsync(scan, time, cancellationToken).ConfigureAwait(false);
        var (temporalDimension, temporal) = ResolveEffectiveTemporal(described, time, cfTemporal);
        return described with { TemporalDimension = temporalDimension, Temporal = temporal };
    }

    private static async Task<TemporalExtent?> ReadTemporalOrNullAsync(
        ZarrCfScan scan, CfCoordinate time, CancellationToken cancellationToken)
    {
        try
        {
            return await ResolveTemporalAsync(scan, time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUndecodableArray(ex))
        {
            return null;
        }
    }

    private static (string? Dimension, TemporalExtent? Extent) ResolveEffectiveTemporal(
        ZarrStoreMetadata described, CfCoordinate? cfTime, TemporalExtent? cfTemporal)
    {
        if (cfTemporal is not null)
        {
            return (cfTime!.Array.Name, cfTemporal);
        }

        if (described.Temporal is not null)
        {
            return (described.TemporalDimension, described.Temporal);
        }

        return (cfTime?.Array.Name ?? described.TemporalDimension, null);
    }

    private static async Task<CfAxes> ReadAxesAsync(
        ZarrCfScan scan, ZarrArrayMetadata primary, CancellationToken cancellationToken)
    {
        var axes = new CfAxes { Primary = primary };
        foreach (var dimension in primary.DimensionNames)
        {
            if (scan.Metadata.Arrays.FirstOrDefault(array => IsCoordinate(array) && array.Name == dimension) is not { } array)
            {
                continue;
            }

            var coordinate = new CfCoordinate(array, await ReadAttributesAsync(scan, array.Name, cancellationToken).ConfigureAwait(false));
            axes = coordinate.Axis switch
            {
                'X' => axes with { X = axes.X ?? coordinate },
                'Y' => axes with { Y = axes.Y ?? coordinate },
                'T' => axes with { T = axes.T ?? coordinate },
                _ => axes,
            };
        }

        return axes;
    }

    // Readers find a time step by its place between the first and the last instant. An axis with another
    // spacing, order or calendar would give them the wrong step, so it has no usable time extent.
    private static async Task<TemporalExtent?> ResolveTemporalAsync(
        ZarrCfScan scan, CfCoordinate time, CancellationToken cancellationToken)
    {
        var values = await ReadValuesAsync(scan, time.Array, cancellationToken).ConfigureAwait(false);
        if (values.Length == 0 || time.Units is not { } units || !time.HasGregorianCalendar
            || (values.Length > 1 && ResolveRegularStep(values, time.Array.ServedDataType) is not > 0)
            || !GdalInfoCoverageEnricher.TryDecodeCfTime(units, values.Min(), values.Max(), out var start, out var end))
        {
            return null;
        }

        return new TemporalExtent(start, end, values.Length);
    }

    private static int ResolveSrid(JsonElement? primaryAttributes, int rootSrid, CfAxes axes)
    {
        if (primaryAttributes is { ValueKind: JsonValueKind.Object } attributes
            && attributes.TryGetProperty("_CRS", out var crs) && crs.ValueKind == JsonValueKind.Object
            && crs.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
            && EpsgUrl().Match(url.GetString() ?? string.Empty) is { Success: true } match)
        {
            return int.Parse(match.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (rootSrid > 0)
        {
            return rootSrid;
        }

        return axes.X?.Units == "degrees_east" && axes.Y?.Units == "degrees_north" ? GeographicSrid : 0;
    }

    // Coordinates are cell centres; the extent is their outer cell edges. A single cell has no
    // spacing to derive its size from, and every reader assumes uniform cells, so an irregular
    // axis (a Gaussian latitude grid, a gap) is not georeferenced.
    private static CfEdges? CellEdges(double[] centres, double? step)
    {
        if (step is not { } resolved)
        {
            return null;
        }

        var low = Math.Min(centres[0], centres[^1]) - (Math.Abs(resolved) / 2);
        var high = Math.Max(centres[0], centres[^1]) + (Math.Abs(resolved) / 2);
        return new CfEdges(low, high, resolved);
    }

    private static double? ResolveRegularStep(double[] values, string dataType)
        => IsFloat32(dataType) ? Float32RegularStep(values) : RegularStep(values);

    internal static double? RegularStep(double[] values)
    {
        if (values.Length < 2)
        {
            return null;
        }

        var step = (values[^1] - values[0]) / (values.Length - 1);
        return RegularStepWithinTolerance(values, step, Math.Abs(step) * RegularGridTolerance);
    }

    internal static double? Float32RegularStep(double[] values)
    {
        if (values.Length < 2)
        {
            return null;
        }

        var step = (values[^1] - values[0]) / (values.Length - 1);
        var maxAbs = values.Max(static value => (float)Math.Abs(value));
        var ulpTolerance = (double)(MathF.BitIncrement(maxAbs) - maxAbs) * 4d;
        return RegularStepWithinTolerance(values, step, Math.Max(Math.Abs(step) * RegularGridTolerance, ulpTolerance));
    }

    private static double? RegularStepWithinTolerance(double[] values, double step, double tolerance)
    {
        var regular = values.Zip(values.Skip(1), (previous, next) => next - previous)
            .All(delta => Math.Abs(delta - step) <= tolerance);
        return Math.Abs(step) > 0 && regular && double.IsFinite(step) ? step : null;
    }

    private static bool IsFloat32(string dataType)
        => dataType.TrimStart('<', '>', '|') is "f4" or "float32";

    private static async Task<double[]> ReadValuesAsync(
        ZarrCfScan scan, ZarrArrayMetadata array, CancellationToken cancellationToken)
    {
        var subset = await new ZarrSubsetReader().ReadSubsetAsync(
            new ZarrSubsetReadParameters
            {
                Reader = scan.Reader,
                Bucket = scan.Bucket,
                RootPath = scan.RootPath,
                Metadata = scan.Metadata,
                Request = new ZarrSubsetRequest { Variable = array.Name, Start = [0], Stop = [array.Shape[0]] },
            },
            cancellationToken).ConfigureAwait(false);
        var size = ZarrSubsetReader.ResolveElementSize(subset.DataType);
        var values = new double[subset.Data.Length / size];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = ZarrValueDecoder.TryDecode(subset.Data.AsSpan(i * size, size), subset.DataType, out var value) ? value : double.NaN;
        }

        return values;
    }

    private static async Task<JsonElement?> ReadAttributesAsync(ZarrCfScan scan, string arrayName, CancellationToken cancellationToken)
    {
        if (scan.Consolidated?.RootElement.TryGetProperty("metadata", out var consolidated) == true
            && consolidated.ValueKind == JsonValueKind.Object
            && consolidated.TryGetProperty(arrayName + "/.zattrs", out var attributes))
        {
            return attributes.Clone();
        }

        var key = string.IsNullOrEmpty(scan.RootPath) ? arrayName + "/.zattrs" : $"{scan.RootPath}/{arrayName}/.zattrs";
        using var document = await ZarrMetadataExtractor.TryReadJsonDocumentAsync(scan.Reader, scan.Bucket, key, cancellationToken)
            .ConfigureAwait(false);
        return document?.RootElement.Clone();
    }

    // A declared multi-dimensional primary first, then every other data variable in store order;
    // the first whose dimensions resolve to both horizontal axes wins, so CF bounds variables
    // (lat_bnds with dims lat, bnds) are passed over.
    private static IEnumerable<ZarrArrayMetadata> PrimaryCandidates(ZarrStoreMetadata metadata)
        => metadata.Arrays
            .Where(array => array.Shape.Length >= 2 && !IsCoordinate(array))
            .OrderBy(array => array.Name == metadata.PrimaryVariable ? 0 : 1);

    internal static bool IsCoordinate(ZarrArrayMetadata array)
        => array.Shape.Length == 1 && array.DimensionNames.Length == 1 && array.DimensionNames[0] == array.Name;

    [GeneratedRegex(@"/EPSG/0/(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex EpsgUrl();

    private sealed record CfAxes(CfCoordinate? X = null, CfCoordinate? Y = null, CfCoordinate? T = null)
    {
        public required ZarrArrayMetadata Primary { get; init; }
    }

    private readonly record struct CfEdges(double Min, double Max, double Step)
    {
        public bool Ascending => Step > 0;
    }

    private sealed record CfCoordinate(ZarrArrayMetadata Array, JsonElement? Attributes)
    {
        public string? Units => Attribute("units");

        public bool HasGregorianCalendar
            => Attribute("calendar")?.ToLowerInvariant() is null or "standard" or "gregorian" or "proleptic_gregorian";

        // CF axis identification: the axis attribute, then standard_name, units, and conventional names.
        public char? Axis => Attribute("axis")?.ToUpperInvariant() switch
        {
            "X" => 'X',
            "Y" => 'Y',
            "T" => 'T',
            _ => (Attribute("standard_name"), Units, Array.Name.ToLowerInvariant()) switch
            {
                ("longitude" or "projection_x_coordinate", _, _) or (_, "degrees_east", _) or (_, _, "lon" or "longitude" or "x") => 'X',
                ("latitude" or "projection_y_coordinate", _, _) or (_, "degrees_north", _) or (_, _, "lat" or "latitude" or "y") => 'Y',
                ("time", _, _) => 'T',
                _ when Units?.Contains(" since ", StringComparison.OrdinalIgnoreCase) == true => 'T',
                _ => null,
            },
        };

        private string? Attribute(string name)
            => Attributes is { ValueKind: JsonValueKind.Object } attributes
                && attributes.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
    }
}
