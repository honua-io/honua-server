// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.ProtocolParity;

// Turns protocol values into the canonical text and EPSG:4326 vertices that ParityComparer compares.
public static class ParityNormalizer
{
    public const string MissingField = "<field missing>";
    public const int Wgs84 = 4326;
    private const double EarthRadius = 6378137.0;
    private static readonly int[] WebMercatorCodes = [3857, 900913, 102100, 102113];
    private static readonly int[] GeographicCodes = [Wgs84, 4269];

    public static string? FromSeed(ParityField field, object? value) => value switch
    {
        null => null,
        DateTimeOffset instant => FormatInstant(instant),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        string text => text,
        _ => throw new ArgumentException($"Unsupported seed value for {field.Name}: {value.GetType().Name}"),
    };

    public static string? FromJson(ParityField field, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number when field.Kind is ParityFieldKind.Timestamp or ParityFieldKind.Date
            => FromEpochMilliseconds(field, value.GetDouble()),
        JsonValueKind.Number => FormatNumber(value.GetDecimal()),
        JsonValueKind.String => FromText(field, value.GetString()),
        _ => value.GetRawText(),
    };

    public static string? FromText(ParityField field, string? text)
    {
        if (text is null)
        {
            return null;
        }

        return field.Kind switch
        {
            ParityFieldKind.WholeNumber when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                => FormatNumber(number),
            ParityFieldKind.Timestamp or ParityFieldKind.Date when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds)
                => FromEpochMilliseconds(field, milliseconds),
            ParityFieldKind.Timestamp when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
                => FormatInstant(instant),
            ParityFieldKind.Date when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
                => instant.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => text,
        };
    }

    public static string FromEpochMilliseconds(ParityField field, double milliseconds)
    {
        var instant = DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
        return field.Kind == ParityFieldKind.Date
            ? instant.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : FormatInstant(instant);
    }

    public static IReadOnlyDictionary<string, string?> Attributes(ParityLayer layer, Func<ParityField, (bool Found, string? Value)> read)
    {
        var attributes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var field in layer.Fields)
        {
            var (found, value) = read(field);
            attributes[field.Name] = found ? value : MissingField;
        }

        return attributes;
    }

    public static IReadOnlyList<ParityVertex> FromGeoJson(JsonElement geometry, int srid)
    {
        var vertices = new List<ParityVertex>();
        if (geometry.ValueKind == JsonValueKind.Object && geometry.TryGetProperty("coordinates", out var coordinates))
        {
            CollectPositions(coordinates, srid, vertices);
        }

        return vertices;
    }

    public static IReadOnlyList<ParityVertex> FromWkt(string wkt, int srid)
    {
        var geometry = new WKTReader().Read(wkt);
        return geometry.Coordinates
            .Select(coordinate => ToWgs84(new(coordinate.X, coordinate.Y, double.IsNaN(coordinate.Z) ? null : coordinate.Z), srid))
            .ToArray();
    }

    // GeoJSON written without a crs member is CRS84 (RFC 7946) unless it inherits one; a named crs
    // member overrides both.
    public static int GeoJsonSrid(JsonElement element, int inherited = Wgs84)
    {
        if (!element.TryGetProperty("crs", out var crs) || crs.ValueKind == JsonValueKind.Null)
        {
            return inherited;
        }

        var name = crs.TryGetProperty("properties", out var properties) && properties.TryGetProperty("name", out var named)
            ? named.GetString()
            : null;
        return SridFromName(name) ?? throw new FormatException($"Unreadable GeoJSON crs member: {crs.GetRawText()}");
    }

    private static int? SridFromName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        if (name.Contains("CRS84", StringComparison.OrdinalIgnoreCase))
        {
            return Wgs84;
        }

        var digits = new string(name.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : null;
    }

    public static ParityVertex ToWgs84(ParityVertex projected, int srid)
    {
        if (WebMercatorCodes.Contains(srid))
        {
            var longitude = projected.X / EarthRadius * 180.0 / Math.PI;
            var latitude = ((2.0 * Math.Atan(Math.Exp(projected.Y / EarthRadius))) - (Math.PI / 2.0)) * 180.0 / Math.PI;
            return projected with { X = longitude, Y = latitude };
        }

        if (UtmNorthZone(srid) is { } zone)
        {
            return UniversalTransverseMercator.ToGeographic(projected, zone);
        }

        return GeographicCodes.Contains(srid)
            ? projected
            : throw new NotSupportedException($"The parity normalizer cannot read coordinates declared in EPSG:{srid}.");
    }

    // NAD83 (269xx) and WGS 84 (326xx) UTM north zones; both datums are within a metre of EPSG:4326.
    private static int? UtmNorthZone(int srid) => srid switch
    {
        >= 26901 and <= 26923 => srid - 26900,
        >= 32601 and <= 32660 => srid - 32600,
        _ => null,
    };

    public static long? ParseFeatureId(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.GetInt64(),
        JsonValueKind.String => ParseFeatureId(id.GetString()),
        _ => null,
    };

    public static long? ParseFeatureId(string? id)
        => long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static void CollectPositions(JsonElement coordinates, int srid, List<ParityVertex> vertices)
    {
        if (coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() == 0)
        {
            return;
        }

        if (coordinates[0].ValueKind == JsonValueKind.Number)
        {
            double? z = coordinates.GetArrayLength() > 2 ? coordinates[2].GetDouble() : null;
            vertices.Add(ToWgs84(new(coordinates[0].GetDouble(), coordinates[1].GetDouble(), z), srid));
            return;
        }

        foreach (var child in coordinates.EnumerateArray())
        {
            CollectPositions(child, srid, vertices);
        }
    }

    private static string FormatInstant(DateTimeOffset instant)
        => instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string FormatNumber(decimal number)
        => (number == decimal.Truncate(number) ? decimal.Truncate(number) : number).ToString(CultureInfo.InvariantCulture);
}
