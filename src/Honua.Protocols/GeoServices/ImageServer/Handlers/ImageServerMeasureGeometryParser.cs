// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Protocols.GeoServices.ImageServer.Services;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal readonly record struct MeasurePoint(double X, double Y, double? Z, int? Srid);

internal readonly record struct MeasureGeometry(
    MeasurePoint[] Points,
    string GeometryType,
    int? Srid,
    IReadOnlyList<MeasurePoint[]>? Rings = null);

internal readonly record struct MeasureGeometryInput(
    string? Raw,
    string GeometryType,
    int? ServiceSrid,
    string ParameterName);

internal static class ImageServerMeasureGeometryParser
{
    private readonly record struct ParsedGeometryContext(
        string NormalizedType,
        int? Srid,
        string ParameterName);

    public static bool TryParseGeometry(
        MeasureGeometryInput input,
        out MeasureGeometry geometry,
        out string? error)
    {
        geometry = default;
        error = null;
        if (string.IsNullOrWhiteSpace(input.Raw))
        {
            error = $"{input.ParameterName} parameter is required.";
            return false;
        }

        var normalizedType = NormalizeGeometryType(input.GeometryType);
        if (normalizedType is null)
        {
            error = $"Unsupported geometryType '{input.GeometryType}'.";
            return false;
        }

        var trimmed = input.Raw.Trim();
        var ctx = new ParsedGeometryContext(normalizedType, input.ServiceSrid, input.ParameterName);
        if (normalizedType == "esriGeometryPoint" && !trimmed.StartsWith('{'))
        {
            return TryParsePointText(trimmed, ctx, out geometry, out error);
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"{input.ParameterName} must be a JSON object.";
                return false;
            }

            var resolved = ctx with { Srid = ImageServerGeometryHelpers.ReadWkid(root) ?? input.ServiceSrid };
            return normalizedType switch
            {
                "esriGeometryPoint" => TryParsePointObject(root, resolved, out geometry, out error),
                "esriGeometryEnvelope" => TryParseEnvelopeObject(root, resolved, out geometry, out error),
                _ => TryParsePolygonObject(root, resolved, out geometry, out error),
            };
        }
        catch (JsonException)
        {
            error = $"{input.ParameterName} must be valid JSON.";
            return false;
        }
    }

    private static bool TryParsePointText(
        string trimmed,
        ParsedGeometryContext ctx,
        out MeasureGeometry geometry,
        out string? error)
    {
        var parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            geometry = default;
            error = $"{ctx.ParameterName} point syntax must be x,y.";
            return false;
        }

        geometry = new MeasureGeometry([new MeasurePoint(x, y, null, ctx.Srid)], ctx.NormalizedType, ctx.Srid);
        error = null;
        return true;
    }

    private static bool TryParsePointObject(
        JsonElement root,
        ParsedGeometryContext ctx,
        out MeasureGeometry geometry,
        out string? error)
    {
        geometry = default;
        if (!TryGetJsonDouble(root, "x", out var x) ||
            !TryGetJsonDouble(root, "y", out var y))
        {
            error = $"{ctx.ParameterName} must include x and y.";
            return false;
        }

        double? z = null;
        if (root.TryGetProperty("z", out var zElement) && zElement.ValueKind == JsonValueKind.Number)
        {
            if (!zElement.TryGetDouble(out var parsedZ) || !double.IsFinite(parsedZ))
            {
                error = $"{ctx.ParameterName} z coordinate must be a finite number.";
                return false;
            }

            z = parsedZ;
        }

        geometry = new MeasureGeometry([new MeasurePoint(x, y, z, ctx.Srid)], ctx.NormalizedType, ctx.Srid);
        error = null;
        return true;
    }

    private static bool TryParseEnvelopeObject(
        JsonElement root,
        ParsedGeometryContext ctx,
        out MeasureGeometry geometry,
        out string? error)
    {
        if (!TryGetJsonDouble(root, "xmin", out var xmin) ||
            !TryGetJsonDouble(root, "ymin", out var ymin) ||
            !TryGetJsonDouble(root, "xmax", out var xmax) ||
            !TryGetJsonDouble(root, "ymax", out var ymax))
        {
            geometry = default;
            error = $"{ctx.ParameterName} envelope must include xmin, ymin, xmax, and ymax.";
            return false;
        }

        MeasurePoint[] envelopeRing =
        [
            new MeasurePoint(xmin, ymin, null, ctx.Srid),
            new MeasurePoint(xmin, ymax, null, ctx.Srid),
            new MeasurePoint(xmax, ymax, null, ctx.Srid),
            new MeasurePoint(xmax, ymin, null, ctx.Srid),
            new MeasurePoint(xmin, ymin, null, ctx.Srid)
        ];
        geometry = new MeasureGeometry(envelopeRing, ctx.NormalizedType, ctx.Srid, [envelopeRing]);
        error = null;
        return true;
    }

    private static bool TryParsePolygonObject(
        JsonElement root,
        ParsedGeometryContext ctx,
        out MeasureGeometry geometry,
        out string? error)
    {
        geometry = default;
        if (!root.TryGetProperty("rings", out var rings) ||
            rings.ValueKind != JsonValueKind.Array ||
            rings.GetArrayLength() == 0)
        {
            error = $"{ctx.ParameterName} polygon must include rings.";
            return false;
        }

        var points = new List<MeasurePoint>();
        var parsedRings = new List<MeasurePoint[]>();
        foreach (var ring in rings.EnumerateArray())
        {
            if (ring.ValueKind != JsonValueKind.Array)
            {
                error = $"{ctx.ParameterName} polygon rings must be arrays of numeric [x, y] pairs.";
                return false;
            }

            if (ring.GetArrayLength() == 0)
            {
                error = $"{ctx.ParameterName} polygon rings must not be empty.";
                return false;
            }

            var ringPoints = TryReadRingPoints(ring, ctx.Srid);
            if (ringPoints is null)
            {
                error = $"{ctx.ParameterName} polygon vertices must be finite numeric [x, y] pairs.";
                return false;
            }

            if (ringPoints.Length < 4)
            {
                error = $"{ctx.ParameterName} polygon rings must include at least four coordinates.";
                return false;
            }

            parsedRings.Add(ringPoints);
            points.AddRange(ringPoints);
        }

        if (points.Count < 4)
        {
            error = $"{ctx.ParameterName} polygon must include at least four coordinates.";
            return false;
        }

        geometry = new MeasureGeometry([.. points], ctx.NormalizedType, ctx.Srid, parsedRings);
        error = null;
        return true;
    }

    private static MeasurePoint[]? TryReadRingPoints(JsonElement ring, int? srid)
    {
        var points = new List<MeasurePoint>();
        foreach (var pair in ring.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array ||
                pair.GetArrayLength() < 2 ||
                pair[0].ValueKind != JsonValueKind.Number ||
                pair[1].ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            if (!pair[0].TryGetDouble(out var x) || !pair[1].TryGetDouble(out var y) ||
                !double.IsFinite(x) || !double.IsFinite(y))
            {
                return null;
            }

            points.Add(new MeasurePoint(x, y, null, srid));
        }

        return points.ToArray();
    }

    private static string? NormalizeGeometryType(string value)
        => value.ToLowerInvariant() switch
        {
            "esrigeometrypoint" => "esriGeometryPoint",
            "esrigeometrypolygon" => "esriGeometryPolygon",
            "esrigeometryenvelope" => "esriGeometryEnvelope",
            _ => null
        };

    private static bool TryGetJsonDouble(JsonElement element, string propertyName, out double value)
    {
        value = 0d;
        return element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.Number &&
               property.TryGetDouble(out value) &&
               double.IsFinite(value);
    }
}
