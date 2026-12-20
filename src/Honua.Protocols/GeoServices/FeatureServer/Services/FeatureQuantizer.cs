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

internal static class FeatureQuantizer
{
    public static bool TryParse(string? raw, out QuantizationTransform? transform, out string? error)
    {
        transform = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(raw);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "quantizationParameters must be a valid JSON object.";
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            // Desktop and browser GSR clients send compatibility-oriented scalar
            // quantizationParameters values that the backing service does not honor
            // (e.g. "quantizationParameters=1"). These parse as valid JSON but are not
            // quantization documents; rejecting them would break out-of-the-box client
            // connections, so a non-object scalar is accepted as a no-op (no transform).
            return true;
        }

        // Only the default "view" mode is supported; "edit" mode has different semantics.
        if (root.TryGetProperty("mode", out var modeElement) &&
            modeElement.ValueKind == JsonValueKind.String &&
            !string.Equals(modeElement.GetString(), "view", StringComparison.OrdinalIgnoreCase))
        {
            error = "quantizationParameters mode must be 'view'.";
            return false;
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
                error = "quantizationParameters originPosition must be 'upperLeft' or 'lowerLeft'.";
                return false;
            }
        }

        if (!TryGetPositiveDouble(root, "tolerance", out var tolerance))
        {
            error = "quantizationParameters requires a positive numeric tolerance.";
            return false;
        }

        if (!root.TryGetProperty("extent", out var extentElement) ||
            extentElement.ValueKind != JsonValueKind.Object ||
            !TryGetDouble(extentElement, "xmin", out var xmin) ||
            !TryGetDouble(extentElement, "ymin", out var ymin) ||
            !TryGetDouble(extentElement, "xmax", out var xmax) ||
            !TryGetDouble(extentElement, "ymax", out var ymax))
        {
            error = "quantizationParameters requires an extent with numeric xmin/ymin/xmax/ymax.";
            return false;
        }

        if (!double.IsFinite((xmax - xmin) / tolerance) || !double.IsFinite((ymax - ymin) / tolerance))
        {
            error = "quantizationParameters extent exceeds the representable range for the requested tolerance.";
            return false;
        }

        // upperLeft anchors at (xmin, ymax); lowerLeft anchors at (xmin, ymin).
        var translateY = string.Equals(originPosition, QuantizationTransform.LowerLeft, StringComparison.Ordinal) ? ymin : ymax;
        transform = new QuantizationTransform(originPosition, tolerance, tolerance, xmin, translateY);
        return true;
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
