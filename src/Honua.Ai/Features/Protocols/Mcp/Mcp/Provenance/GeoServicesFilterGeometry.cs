// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Honua.Ai.Protocols.Mcp.Provenance;

// honua_query_features takes GeoJSON, but the recorded request replays against the GeoServices query
// endpoint, which reads GeoServices JSON and tells exterior rings (clockwise) from holes by their winding.
internal readonly record struct GeoServicesFilterGeometry(string GeometryType, string Json)
{
    public static GeoServicesFilterGeometry FromGeoJson(JsonElement geometry)
    {
        var coordinates = geometry.GetProperty("coordinates");
        return geometry.GetProperty("type").GetString() switch
        {
            "Point" => new("esriGeometryPoint", WritePoint(coordinates)),
            "MultiPoint" => new("esriGeometryMultipoint", WriteObject("points", writer => WritePositions(writer, coordinates.EnumerateArray()))),
            "LineString" => new("esriGeometryPolyline", WriteParts("paths", [coordinates.EnumerateArray()])),
            "MultiLineString" => new("esriGeometryPolyline", WriteParts("paths", coordinates.EnumerateArray().Select(static IEnumerable<JsonElement> (path) => path.EnumerateArray()))),
            "Polygon" => new("esriGeometryPolygon", WriteParts("rings", OrientRings(coordinates))),
            "MultiPolygon" => new("esriGeometryPolygon", WriteParts("rings", coordinates.EnumerateArray().SelectMany(OrientRings))),
            var type => throw new ArgumentException($"Unsupported filter geometry type '{type}'.", nameof(geometry)),
        };
    }

    private static string WritePoint(JsonElement position)
    {
        var isEmpty = position.GetArrayLength() < 2;
        return WriteJson(writer =>
        {
            writer.WriteStartObject();
            WriteOrdinate(writer, "x", isEmpty ? default : position[0]);
            WriteOrdinate(writer, "y", isEmpty ? default : position[1]);
            writer.WriteEndObject();
        });
    }

    private static void WriteOrdinate(Utf8JsonWriter writer, string name, JsonElement ordinate)
    {
        writer.WritePropertyName(name);
        if (ordinate.ValueKind == JsonValueKind.Undefined)
        {
            writer.WriteNullValue();
            return;
        }

        ordinate.WriteTo(writer);
    }

    private static string WriteParts(string propertyName, IEnumerable<IEnumerable<JsonElement>> parts)
        => WriteObject(propertyName, writer =>
        {
            writer.WriteStartArray();
            foreach (var part in parts)
            {
                WritePositions(writer, part);
            }

            writer.WriteEndArray();
        });

    private static string WriteObject(string propertyName, Action<Utf8JsonWriter> writeValue)
        => WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName(propertyName);
            writeValue(writer);
            writer.WriteEndObject();
        });

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // The intersects filter is two-dimensional, so elevation ordinates are left out.
    private static void WritePositions(Utf8JsonWriter writer, IEnumerable<JsonElement> positions)
    {
        writer.WriteStartArray();
        foreach (var position in positions)
        {
            writer.WriteStartArray();
            position[0].WriteTo(writer);
            position[1].WriteTo(writer);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }

    private static IEnumerable<IEnumerable<JsonElement>> OrientRings(JsonElement polygon)
        => polygon.EnumerateArray().Select(static IEnumerable<JsonElement> (ring, index) =>
        {
            var positions = ring.EnumerateArray().ToArray();
            var isExterior = index == 0;
            return IsCounterClockwise(positions) == isExterior ? Enumerable.Reverse(positions) : positions;
        });

    private static bool IsCounterClockwise(JsonElement[] ring)
    {
        var doubledArea = 0d;
        for (var i = 0; i < ring.Length - 1; i++)
        {
            doubledArea += (ring[i][0].GetDouble() * ring[i + 1][1].GetDouble())
                - (ring[i + 1][0].GetDouble() * ring[i][1].GetDouble());
        }

        return doubledArea > 0;
    }
}
