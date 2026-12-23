// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Protocols.GeoServices.ImageServer.Services;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal readonly record struct MeasurePoint
{
    public required double X { get; init; }
    public required double Y { get; init; }
    public double? Z { get; init; }
    public int? Srid { get; init; }
}

internal readonly record struct MeasureGeometry
{
    public required MeasurePoint[] Points { get; init; }
    public required string GeometryType { get; init; }
    public int? Srid { get; init; }
    public IReadOnlyList<MeasurePoint[]>? Rings { get; init; }
}

internal readonly record struct MeasureGeometryInput
{
    public string? Raw { get; init; }
    public required string GeometryType { get; init; }
    public int? ServiceSrid { get; init; }
    public required string ParameterName { get; init; }
}

internal readonly record struct MeasureParseResult
{
    public MeasureGeometry Geometry { get; init; }
    public string? Error { get; init; }
    public bool IsValid => Error is null;

    public static MeasureParseResult Success(MeasureGeometry geometry)
        => new() { Geometry = geometry };

    public static MeasureParseResult Fail(string error)
        => new() { Error = error };
}

internal static class ImageServerMeasureGeometryParser
{
    private readonly record struct ParsedGeometryContext(
        string NormalizedType,
        int? Srid,
        string ParameterName);

    public static MeasureParseResult ParseGeometry(MeasureGeometryInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Raw))
        {
            return MeasureParseResult.Fail($"{input.ParameterName} parameter is required.");
        }

        var normalizedType = NormalizeGeometryType(input.GeometryType);
        if (normalizedType is null)
        {
            return MeasureParseResult.Fail($"Unsupported geometryType '{input.GeometryType}'.");
        }

        var trimmed = input.Raw.Trim();
        var ctx = new ParsedGeometryContext(normalizedType, input.ServiceSrid, input.ParameterName);
        return normalizedType == "esriGeometryPoint" && !trimmed.StartsWith('{')
            ? ParsePointText(trimmed, ctx)
            : ParseJsonGeometry(trimmed, ctx);
    }

    private static MeasureParseResult ParseJsonGeometry(string trimmed, ParsedGeometryContext ctx)
    {
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return MeasureParseResult.Fail($"{ctx.ParameterName} must be a JSON object.");
            }

            var resolved = ctx with { Srid = ImageServerGeometryHelpers.ReadWkid(root) ?? ctx.Srid };
            return ctx.NormalizedType switch
            {
                "esriGeometryPoint" => ParsePointObject(root, resolved),
                "esriGeometryEnvelope" => ParseEnvelopeObject(root, resolved),
                _ => ParsePolygonObject(root, resolved),
            };
        }
        catch (JsonException)
        {
            return MeasureParseResult.Fail($"{ctx.ParameterName} must be valid JSON.");
        }
    }

    private static MeasureParseResult ParsePointText(string trimmed, ParsedGeometryContext ctx)
    {
        var parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            return MeasureParseResult.Fail($"{ctx.ParameterName} point syntax must be x,y.");
        }

        var point = new MeasurePoint { X = x, Y = y, Srid = ctx.Srid };
        return MeasureParseResult.Success(new MeasureGeometry
        {
            Points = [point],
            GeometryType = ctx.NormalizedType,
            Srid = ctx.Srid,
        });
    }

    private static MeasureParseResult ParsePointObject(JsonElement root, ParsedGeometryContext ctx)
    {
        if (ReadFiniteJsonDouble(root, "x") is not { } x ||
            ReadFiniteJsonDouble(root, "y") is not { } y)
        {
            return MeasureParseResult.Fail($"{ctx.ParameterName} must include x and y.");
        }

        double? z = null;
        if (root.TryGetProperty("z", out var zElement) && zElement.ValueKind == JsonValueKind.Number)
        {
            if (!zElement.TryGetDouble(out var parsedZ) || !double.IsFinite(parsedZ))
            {
                return MeasureParseResult.Fail($"{ctx.ParameterName} z coordinate must be a finite number.");
            }

            z = parsedZ;
        }

        var point = new MeasurePoint { X = x, Y = y, Z = z, Srid = ctx.Srid };
        return MeasureParseResult.Success(new MeasureGeometry
        {
            Points = [point],
            GeometryType = ctx.NormalizedType,
            Srid = ctx.Srid,
        });
    }

    private static MeasureParseResult ParseEnvelopeObject(JsonElement root, ParsedGeometryContext ctx)
    {
        if (ReadFiniteJsonDouble(root, "xmin") is not { } xmin ||
            ReadFiniteJsonDouble(root, "ymin") is not { } ymin ||
            ReadFiniteJsonDouble(root, "xmax") is not { } xmax ||
            ReadFiniteJsonDouble(root, "ymax") is not { } ymax)
        {
            return MeasureParseResult.Fail($"{ctx.ParameterName} envelope must include xmin, ymin, xmax, and ymax.");
        }

        MeasurePoint[] envelopeRing =
        [
            new() { X = xmin, Y = ymin, Srid = ctx.Srid },
            new() { X = xmin, Y = ymax, Srid = ctx.Srid },
            new() { X = xmax, Y = ymax, Srid = ctx.Srid },
            new() { X = xmax, Y = ymin, Srid = ctx.Srid },
            new() { X = xmin, Y = ymin, Srid = ctx.Srid },
        ];
        return MeasureParseResult.Success(new MeasureGeometry
        {
            Points = envelopeRing,
            GeometryType = ctx.NormalizedType,
            Srid = ctx.Srid,
            Rings = [envelopeRing],
        });
    }

    private static MeasureParseResult ParsePolygonObject(JsonElement root, ParsedGeometryContext ctx)
    {
        if (!root.TryGetProperty("rings", out var rings) ||
            rings.ValueKind != JsonValueKind.Array ||
            rings.GetArrayLength() == 0)
        {
            return MeasureParseResult.Fail($"{ctx.ParameterName} polygon must include rings.");
        }

        var points = new List<MeasurePoint>();
        var parsedRings = new List<MeasurePoint[]>();
        foreach (var ring in rings.EnumerateArray())
        {
            var (ringPoints, ringError) = ParsePolygonRing(ring, ctx);
            if (ringError is not null)
            {
                return MeasureParseResult.Fail(ringError);
            }

            parsedRings.Add(ringPoints!);
            points.AddRange(ringPoints!);
        }

        if (points.Count < 4)
        {
            return MeasureParseResult.Fail($"{ctx.ParameterName} polygon must include at least four coordinates.");
        }

        return MeasureParseResult.Success(new MeasureGeometry
        {
            Points = [.. points],
            GeometryType = ctx.NormalizedType,
            Srid = ctx.Srid,
            Rings = parsedRings,
        });
    }

    private static (MeasurePoint[]? Points, string? Error) ParsePolygonRing(JsonElement ring, ParsedGeometryContext ctx)
    {
        if (ring.ValueKind != JsonValueKind.Array)
        {
            return (null, $"{ctx.ParameterName} polygon rings must be arrays of numeric [x, y] pairs.");
        }

        if (ring.GetArrayLength() == 0)
        {
            return (null, $"{ctx.ParameterName} polygon rings must not be empty.");
        }

        var ringPoints = ReadRingPoints(ring, ctx.Srid);
        if (ringPoints is null)
        {
            return (null, $"{ctx.ParameterName} polygon vertices must be finite numeric [x, y] pairs.");
        }

        return ringPoints.Length < 4
            ? (null, $"{ctx.ParameterName} polygon rings must include at least four coordinates.")
            : (ringPoints, null);
    }

    private static MeasurePoint[]? ReadRingPoints(JsonElement ring, int? srid)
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

            points.Add(new MeasurePoint { X = x, Y = y, Srid = srid });
        }

        return points.ToArray();
    }

    private static string? NormalizeGeometryType(string value)
    {
        if (string.Equals(value, "esriGeometryPoint", StringComparison.OrdinalIgnoreCase))
        {
            return "esriGeometryPoint";
        }

        if (string.Equals(value, "esriGeometryPolygon", StringComparison.OrdinalIgnoreCase))
        {
            return "esriGeometryPolygon";
        }

        return string.Equals(value, "esriGeometryEnvelope", StringComparison.OrdinalIgnoreCase)
            ? "esriGeometryEnvelope"
            : null;
    }

    private static double? ReadFiniteJsonDouble(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) &&
           property.ValueKind == JsonValueKind.Number &&
           property.TryGetDouble(out var value) &&
           double.IsFinite(value)
            ? value
            : null;
}
