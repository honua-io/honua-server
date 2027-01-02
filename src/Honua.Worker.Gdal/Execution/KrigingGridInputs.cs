// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using NetTopologySuite;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Worker.Gdal.Execution;

internal static class KrigingGridInputs
{
    internal const double MaxAbsValue = float.MaxValue;

    public static bool TryReadSamples(
        byte[] geoJsonBytes,
        string? zField,
        int maxSamples,
        out List<KrigingSample> samples,
        out string failure)
    {
        ArgumentNullException.ThrowIfNull(geoJsonBytes);
        samples = [];
        var (features, readFailure) = ReadFeatureCollection(geoJsonBytes);
        if (readFailure is not null || features is null)
        {
            failure = readFailure ?? "'points' is not a readable GeoJSON FeatureCollection";
            return false;
        }

        if (features.Count > maxSamples)
        {
            failure = $"'points' contains {features.Count.ToString(CultureInfo.InvariantCulture)} features, "
                + $"which exceeds the configured MaxKrigingSamples={maxSamples.ToString(CultureInfo.InvariantCulture)}";
            return false;
        }

        var field = string.IsNullOrWhiteSpace(zField) ? null : zField.Trim();
        var extent = CoordinateExtent.Empty;
        foreach (var feature in features)
        {
            var sampleResult = ReadSample(feature, field);
            if (sampleResult.Error is not null)
            {
                failure = sampleResult.Error;
                samples.Clear();
                return false;
            }

            extent = extent.Expand(sampleResult.Sample.X, sampleResult.Sample.Y);
            samples.Add(sampleResult.Sample);
        }

        if (!extent.HasFiniteSpan)
        {
            failure = "'points' coordinate extent exceeds finite bounds";
            samples.Clear();
            return false;
        }

        failure = "";
        return true;
    }

    public static string? ValidateIdwPointZ(byte[] geoJsonBytes)
    {
        ArgumentNullException.ThrowIfNull(geoJsonBytes);
        var (features, readFailure) = ReadFeatureCollection(geoJsonBytes);
        if (readFailure is not null || features is null)
        {
            return readFailure ?? "'points' is not a readable GeoJSON FeatureCollection";
        }

        // gdal_grid skips features without a geometry.
        var located = features.Where(static feature => feature.Geometry is { IsEmpty: false }).ToList();
        return located.Count == 0
            ? "'points' contained no features with a geometry"
            : located.Select(ValidateIdwFeatureZ).FirstOrDefault(static error => error is not null);
    }

    private static string? ValidateIdwFeatureZ(IFeature feature)
    {
        if (feature.Geometry is not (Point or MultiPoint))
        {
            return "every 'points' feature must carry a Point geometry";
        }

        foreach (var coord in feature.Geometry.Coordinates)
        {
            if (!double.IsFinite(coord.X) || !double.IsFinite(coord.Y))
            {
                return "every 'points' feature must carry finite X and Y coordinates";
            }

            if (!double.IsFinite(coord.Z))
            {
                return "features carry no Z ordinate; supply 'zField' to name the attribute to interpolate";
            }
        }

        return null;
    }

    // The library reader defaults to two dimensions and drops the Z ordinate.
    private static GeoJsonReader CreateReaderWithZ()
        => new(NtsGeometryServices.Instance.CreateGeometryFactory(), new Newtonsoft.Json.JsonSerializerSettings(), dimension: 3);

    private static (FeatureCollection? Features, string? Failure) ReadFeatureCollection(byte[] geoJsonBytes)
    {
        FeatureCollection features;
        try
        {
            using var reader = new StreamReader(new MemoryStream(geoJsonBytes), Encoding.UTF8);
            features = CreateReaderWithZ().Read<FeatureCollection>(reader.ReadToEnd())
                ?? throw new InvalidOperationException("GeoJSON parser returned null.");
        }
        catch (Exception ex) when (ex is JsonException or Newtonsoft.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            return (null, "'points' is not a readable GeoJSON FeatureCollection");
        }

        return features.Count == 0
            ? (null, "'points' contained no features")
            : (features, null);
    }

    public static KrigingGrid BuildGrid(IReadOnlyList<KrigingSample> samples, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var extent = ComputeFiniteExtent(samples).WithMinimumSpan();
        if (!extent.HasFiniteSpan)
        {
            throw new ArgumentException("Kriging sample coordinate extent exceeds finite bounds.", nameof(samples));
        }

        return new KrigingGrid(
            extent.MinX, extent.MinY, extent.SpanX / width, extent.SpanY / height, width, height);
    }

    private static (KrigingSample Sample, string? Error) ReadSample(IFeature feature, string? zField)
    {
        if (feature.Geometry is not Point point || point.IsEmpty)
        {
            return (default, "every 'points' feature must carry a non-empty Point geometry");
        }

        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
        {
            return (default, "every 'points' feature must carry finite X and Y coordinates");
        }

        var (value, valueError) = ReadSampleValue(feature, point, zField);
        if (valueError is not null)
        {
            return (default, valueError);
        }

        if (Math.Abs(value) > MaxAbsValue)
        {
            return (default, $"sample value {value.ToString("R", CultureInfo.InvariantCulture)} exceeds the "
                + $"supported magnitude {MaxAbsValue.ToString("R", CultureInfo.InvariantCulture)}; "
                + "rescale the values (for example to different units) before interpolating");
        }

        return (new KrigingSample(point.X, point.Y, value), null);
    }

    private static (double Value, string? Error) ReadSampleValue(IFeature feature, Point point, string? zField)
    {
        if (zField is not null)
        {
            return TryReadAttribute(feature, zField, out var attrValue)
                ? (attrValue, null)
                : (0d, $"feature is missing a finite numeric '{zField}' attribute");
        }

        return double.IsFinite(point.Coordinate.Z)
            ? (point.Coordinate.Z, null)
            : (0d, "features carry no Z ordinate; supply 'zField' to name the attribute to interpolate");
    }

    private static CoordinateExtent ComputeFiniteExtent(IReadOnlyList<KrigingSample> samples)
    {
        if (samples.Count == 0)
        {
            throw new ArgumentException("At least one sample is required to build a kriging grid.", nameof(samples));
        }

        var extent = CoordinateExtent.Empty;
        foreach (var sample in samples)
        {
            if (!double.IsFinite(sample.X) || !double.IsFinite(sample.Y))
            {
                throw new ArgumentException("Kriging sample coordinates must be finite.", nameof(samples));
            }

            extent = extent.Expand(sample.X, sample.Y);
        }

        return extent;
    }

    private readonly record struct CoordinateExtent
    {
        public double MinX { get; init; }

        public double MaxX { get; init; }

        public double MinY { get; init; }

        public double MaxY { get; init; }

        public static CoordinateExtent Empty => new()
        {
            MinX = double.MaxValue,
            MaxX = double.MinValue,
            MinY = double.MaxValue,
            MaxY = double.MinValue,
        };

        public double SpanX => MaxX - MinX;

        public double SpanY => MaxY - MinY;

        public bool HasFiniteSpan => double.IsFinite(SpanX) && double.IsFinite(SpanY);

        public CoordinateExtent Expand(double x, double y) => new()
        {
            MinX = Math.Min(MinX, x),
            MaxX = Math.Max(MaxX, x),
            MinY = Math.Min(MinY, y),
            MaxY = Math.Max(MaxY, y),
        };

        public CoordinateExtent WithMinimumSpan()
        {
            var (minX, maxX) = MaxX <= MinX ? (MinX - 0.5d, MaxX + 0.5d) : (MinX, MaxX);
            var (minY, maxY) = MaxY <= MinY ? (MinY - 0.5d, MaxY + 0.5d) : (MinY, MaxY);
            return new()
            {
                MinX = minX,
                MaxX = maxX,
                MinY = minY,
                MaxY = maxY,
            };
        }
    }

    public static async Task WriteGridAsync(
        string rasterPath,
        KrigingGrid grid,
        double[] values,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);

        // Flush bounded batches even for a one-row grid; never buffer the whole payload.
        cancellationToken.ThrowIfCancellationRequested();
        await using var writer = new StreamWriter(rasterPath, false, new UTF8Encoding(false));
        await writer.WriteAsync("ncols " + Format(grid.Width) + "\n").ConfigureAwait(false);
        await writer.WriteAsync("nrows " + Format(grid.Height) + "\n").ConfigureAwait(false);
        await writer.WriteAsync("xllcorner " + Format(grid.MinX) + "\n").ConfigureAwait(false);
        await writer.WriteAsync("yllcorner " + Format(grid.MinY) + "\n").ConfigureAwait(false);
        await writer.WriteAsync("cellsize " + Format(grid.CellWidth) + "\n").ConfigureAwait(false);

        var line = new StringBuilder();
        for (var row = 0; row < grid.Height; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            line.Clear();
            for (var column = 0; column < grid.Width; column++)
            {
                if (column > 0)
                {
                    line.Append(' ');
                }

                line.Append(FormatCell(values[(row * grid.Width) + column]));
                if (line.Length >= 8192)
                {
                    await writer.WriteAsync(line.ToString().AsMemory(), cancellationToken).ConfigureAwait(false);
                    line.Clear();
                }
            }

            line.Append('\n');
            await writer.WriteAsync(line.ToString().AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static IEnumerable<string> ExtentArguments(KrigingGrid grid)
        => ["-a_ullr", Format(grid.MinX), Format(grid.MaxY), Format(grid.MaxX), Format(grid.MinY)];

    private static bool TryReadAttribute(IFeature feature, string field, out double value)
    {
        value = 0d;
        var attributes = feature.Attributes;
        if (attributes is null || !attributes.Exists(field))
        {
            return false;
        }

        var raw = attributes[field];
        switch (raw)
        {
            case null:
                return false;
            case double d:
                value = d;
                break;
            case float f:
                value = f;
                break;
            case decimal m:
                value = (double)m;
                break;
            case long l:
                value = l;
                break;
            case int i:
                value = i;
                break;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                break;
            default:
                return false;
        }

        return double.IsFinite(value);
    }

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string FormatCell(double value)
        => value.ToString("0.0##################", CultureInfo.InvariantCulture);

    private static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);
}

internal readonly record struct KrigingGrid(
    double MinX,
    double MinY,
    double CellWidth,
    double CellHeight,
    int Width,
    int Height)
{
    public double MaxY => MinY + (CellHeight * Height);

    public double MaxX => MinX + (CellWidth * Width);

    public double CentreX(int column) => MinX + ((column + 0.5d) * CellWidth);

    public double CentreY(int row) => MaxY - ((row + 0.5d) * CellHeight);
}
