// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed record QuantizationTransform(
    string OriginPosition,
    double ScaleX,
    double ScaleY,
    double TranslateX,
    double TranslateY)
{
    public const string UpperLeft = "upperLeft";

    public const string LowerLeft = "lowerLeft";

    public long QuantizeX(double x)
        => (long)Math.Round((x - TranslateX) / ScaleX, MidpointRounding.AwayFromZero);

    public long QuantizeY(double y)
        => string.Equals(OriginPosition, LowerLeft, StringComparison.Ordinal)
            ? (long)Math.Round((y - TranslateY) / ScaleY, MidpointRounding.AwayFromZero)
            : (long)Math.Round((TranslateY - y) / ScaleY, MidpointRounding.AwayFromZero);
}

internal readonly record struct QuantizationParseResult(QuantizationTransform? Transform, string? Error);

internal static class FeatureQuantizer
{
    private const double DefaultQuantizationGridResolution = 10_000d;

    public static QuantizationParseResult Parse(string? raw, double? maxAllowableOffset = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new QuantizationParseResult(null, null);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            return new QuantizationParseResult(null, "quantizationParameters must be a valid JSON object.");
        }

        using (document)
        {
            return ParseDocumentRoot(document.RootElement, maxAllowableOffset);
        }
    }

    private static QuantizationParseResult ParseDocumentRoot(JsonElement root, double? maxAllowableOffset)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            // Desktop and browser GSR clients send compatibility-oriented scalar values
            // (e.g. "quantizationParameters=1"); accept non-object scalars as a no-op.
            return new QuantizationParseResult(null, null);
        }

        var (originPosition, headerError) = ReadModeAndOrigin(root);
        if (headerError is not null)
        {
            return new QuantizationParseResult(null, headerError);
        }

        var extent = ReadExtent(root);
        if (extent is null)
        {
            return new QuantizationParseResult(null, "quantizationParameters requires an extent with numeric xmin/ymin/xmax/ymax.");
        }

        var (xmin, ymin, xmax, ymax) = extent.Value;
        var (scaleX, scaleY, scaleError) = ResolveQuantizationScales(root, (xmax - xmin, ymax - ymin), maxAllowableOffset);
        if (scaleError is not null)
        {
            return new QuantizationParseResult(null, scaleError);
        }

        if (!double.IsFinite((xmax - xmin) / scaleX) || !double.IsFinite((ymax - ymin) / scaleY))
        {
            return new QuantizationParseResult(null, "quantizationParameters extent exceeds the representable range for the requested tolerance.");
        }

        // upperLeft anchors at (xmin, ymax); lowerLeft anchors at (xmin, ymin).
        var translateY = string.Equals(originPosition, QuantizationTransform.LowerLeft, StringComparison.Ordinal) ? ymin : ymax;
        return new QuantizationParseResult(new QuantizationTransform(originPosition, scaleX, scaleY, xmin, translateY), null);
    }

    private static (string OriginPosition, string? Error) ReadModeAndOrigin(JsonElement root)
    {
        if (root.TryGetProperty("mode", out var modeElement) &&
            modeElement.ValueKind == JsonValueKind.String &&
            !string.Equals(modeElement.GetString(), "view", StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, "quantizationParameters mode must be 'view'.");
        }

        var originPosition = QuantizationTransform.UpperLeft;
        if (root.TryGetProperty("originPosition", out var originElement) &&
            originElement.ValueKind == JsonValueKind.String)
        {
            var origin = originElement.GetString();
            if (string.Equals(origin, QuantizationTransform.LowerLeft, StringComparison.OrdinalIgnoreCase))
            {
                originPosition = QuantizationTransform.LowerLeft;
            }
            else if (!string.Equals(origin, QuantizationTransform.UpperLeft, StringComparison.OrdinalIgnoreCase))
            {
                return (string.Empty, "quantizationParameters originPosition must be 'upperLeft' or 'lowerLeft'.");
            }
        }

        return (originPosition, null);
    }

    private static (double MinX, double MinY, double MaxX, double MaxY)? ReadExtent(JsonElement root)
    {
        if (!root.TryGetProperty("extent", out var extentElement) ||
            extentElement.ValueKind != JsonValueKind.Object ||
            !TryGetDouble(extentElement, "xmin", out var xmin) ||
            !TryGetDouble(extentElement, "ymin", out var ymin) ||
            !TryGetDouble(extentElement, "xmax", out var xmax) ||
            !TryGetDouble(extentElement, "ymax", out var ymax))
        {
            return null;
        }

        return (xmin, ymin, xmax, ymax);
    }

    private static (double ScaleX, double ScaleY, string? Error) ResolveQuantizationScales(
        JsonElement root,
        (double SpanX, double SpanY) extentSpan,
        double? maxAllowableOffset)
    {
        if (root.TryGetProperty("tolerance", out var toleranceElement) &&
            toleranceElement.ValueKind != JsonValueKind.Null)
        {
            if (!TryGetPositiveDouble(root, "tolerance", out var tolerance))
            {
                return (0, 0, "quantizationParameters requires a positive numeric tolerance.");
            }

            return (tolerance, tolerance, null);
        }

        if (maxAllowableOffset is > 0 && double.IsFinite(maxAllowableOffset.Value))
        {
            return (maxAllowableOffset.Value, maxAllowableOffset.Value, null);
        }

        var (spanX, spanY) = extentSpan;
        if (!double.IsFinite(spanX) || !double.IsFinite(spanY) || spanX < 0 || spanY < 0 || (spanX <= 0 && spanY <= 0))
        {
            return (0, 0, "quantizationParameters requires a positive extent span when tolerance is omitted.");
        }

        var scaleX = spanX > 0 ? spanX / DefaultQuantizationGridResolution : spanY / DefaultQuantizationGridResolution;
        var scaleY = spanY > 0 ? spanY / DefaultQuantizationGridResolution : spanX / DefaultQuantizationGridResolution;
        return (scaleX, scaleY, null);
    }

    public static QueryResponse Apply(QueryResponse response, QuantizationTransform transform)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(transform);

        GeoServicesFeature[]? features = response.Features;
        if (features is { Length: > 0 })
        {
            var quantized = new GeoServicesFeature[features.Length];
            for (var i = 0; i < features.Length; i++)
            {
                var feature = features[i];
                quantized[i] = new GeoServicesFeature
                {
                    Attributes = feature.Attributes,
                    Geometry = feature.Geometry is { } geometry ? Quantize(geometry, transform) : null,
                    Centroid = feature.Centroid is { } centroid ? Quantize(centroid, transform) : null,
                    IncludeGeometry = feature.IncludeGeometry,
                };
            }

            features = quantized;
        }

        return new QueryResponse
        {
            GeometryType = response.GeometryType,
            SpatialReference = response.SpatialReference,
            DisplayFieldName = response.DisplayFieldName,
            Fields = response.Fields,
            HasZ = response.HasZ,
            HasM = response.HasM,
            ObjectIdFieldName = response.ObjectIdFieldName,
            ObjectIds = response.ObjectIds,
            Count = response.Count,
            Extent = response.Extent,
            UniqueIdField = response.UniqueIdField,
            GlobalIdFieldName = response.GlobalIdFieldName,
            Features = features,
            ExceededTransferLimit = response.ExceededTransferLimit,
            Transform = new GeoServicesTransform
            {
                OriginPosition = transform.OriginPosition,
                Scale = [transform.ScaleX, transform.ScaleY],
                Translate = [transform.TranslateX, transform.TranslateY],
            },
        };
    }

    public static GeoServicesGeometry Quantize(GeoServicesGeometry geometry, QuantizationTransform transform)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(transform);

        if (geometry.Rings is { } rings)
        {
            return CloneWith(geometry, rings: QuantizePolygonRings(rings, transform));
        }

        if (geometry.Paths is { } paths)
        {
            return CloneWith(geometry, paths: QuantizeRingSet(paths, transform));
        }

        if (geometry.Points is { } points)
        {
            return CloneWith(geometry, points: QuantizeRing(points, transform));
        }

        if (geometry.X is { } x && geometry.Y is { } y)
        {
            return CloneWith(geometry, x: transform.QuantizeX(x), y: transform.QuantizeY(y));
        }

        return geometry;
    }

    private const int MinimumDistinctRingVertices = 3;

    // A ring smaller than the tolerance collapses onto repeated grid points. Repeated vertices are
    // dropped, and a ring left with fewer than three distinct vertices plus its closing one is removed.
    private static double[][][] QuantizePolygonRings(double[][][] rings, QuantizationTransform transform)
        => rings
            .Select(ring => WithoutRepeatedVertices(QuantizeRing(ring, transform)))
            .Where(ring => DistinctVertexCount(ring) >= MinimumDistinctRingVertices)
            .ToArray();

    // In a delta-encoded ring a zero delta after the first vertex repeats the previous vertex.
    private static double[][] WithoutRepeatedVertices(double[][] deltaEncodedRing)
        => deltaEncodedRing
            .Where((delta, index) => index == 0 || delta.Length < 2 || delta[0] != 0 || delta[1] != 0)
            .ToArray();

    private static int DistinctVertexCount(double[][] deltaEncodedRing)
    {
        var vertices = new HashSet<(double X, double Y)>();
        double x = 0;
        double y = 0;
        foreach (var delta in deltaEncodedRing.Where(point => point.Length >= 2))
        {
            x += delta[0];
            y += delta[1];
            vertices.Add((x, y));
        }

        return vertices.Count;
    }

    private static double[][][] QuantizeRingSet(double[][][] ringSet, QuantizationTransform transform)
    {
        var result = new double[ringSet.Length][][];
        for (var i = 0; i < ringSet.Length; i++)
        {
            result[i] = QuantizeRing(ringSet[i], transform);
        }

        return result;
    }

    private static double[][] QuantizeRing(double[][] ring, QuantizationTransform transform)
    {
        var result = new double[ring.Length][];
        long previousX = 0;
        long previousY = 0;
        for (var i = 0; i < ring.Length; i++)
        {
            var point = ring[i];
            if (point.Length < 2)
            {
                result[i] = point;
                continue;
            }

            var quantizedX = transform.QuantizeX(point[0]);
            var quantizedY = transform.QuantizeY(point[1]);
            var deltaX = i == 0 ? quantizedX : quantizedX - previousX;
            var deltaY = i == 0 ? quantizedY : quantizedY - previousY;
            previousX = quantizedX;
            previousY = quantizedY;

            // Preserve any additional ordinates (Z/M) unchanged after the quantized X/Y.
            var encoded = new double[point.Length];
            encoded[0] = deltaX;
            encoded[1] = deltaY;
            for (var ordinate = 2; ordinate < point.Length; ordinate++)
            {
                encoded[ordinate] = point[ordinate];
            }

            result[i] = encoded;
        }

        return result;
    }

    private static GeoServicesGeometry CloneWith(
        GeoServicesGeometry source,
        double? x = null,
        double? y = null,
        double[][]? points = null,
        double[][][]? paths = null,
        double[][][]? rings = null)
        => new()
        {
            HasZ = source.HasZ,
            HasM = source.HasM,
            X = x ?? (points is null && paths is null && rings is null ? source.X : null),
            Y = y ?? (points is null && paths is null && rings is null ? source.Y : null),
            Z = source.Z,
            M = source.M,
            Xmin = source.Xmin,
            Ymin = source.Ymin,
            Xmax = source.Xmax,
            Ymax = source.Ymax,
            Points = points ?? source.Points,
            Paths = paths ?? source.Paths,
            Rings = rings ?? source.Rings,
            SpatialReference = source.SpatialReference,
        };

    private static bool TryGetPositiveDouble(JsonElement element, string property, out double value)
        => TryGetDouble(element, property, out value) && value > 0;

    private static bool TryGetDouble(JsonElement element, string property, out double value)
    {
        value = 0;
        if (!element.TryGetProperty(property, out var child))
        {
            return false;
        }

        var parsed = child.ValueKind switch
        {
            JsonValueKind.Number when child.TryGetDouble(out value) => true,
            JsonValueKind.String when double.TryParse(child.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) => true,
            _ => false,
        };
        return parsed && double.IsFinite(value);
    }
}
