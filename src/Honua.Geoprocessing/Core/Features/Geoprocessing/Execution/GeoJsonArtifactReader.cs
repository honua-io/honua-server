// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using NetTopologySuite;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

internal sealed class GeoJsonArtifactReader
{
    private readonly GeometryFactory _factory;

    public GeoJsonArtifactReader(int srid)
    {
        _factory = NtsGeometryServices.Instance.CreateGeometryFactory(srid);
    }

    public int Srid => _factory.SRID;

    public T? Read<T>(string json) where T : class
    {
        ArgumentNullException.ThrowIfNull(json);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (typeof(T) == typeof(FeatureCollection))
        {
            return (T?)(object?)ReadFeatureCollectionElement(root);
        }

        if (typeof(T) == typeof(Feature) || typeof(T) == typeof(IFeature))
        {
            return (T?)(object?)ReadFeatureElement(root);
        }

        if (typeof(Geometry).IsAssignableFrom(typeof(T)))
        {
            var geometry = ReadGeometryElement(root);
            return geometry is null
                ? null
                : geometry as T ?? throw new JsonException($"Expected GeoJSON geometry of type '{typeof(T).Name}'.");
        }

        throw new NotSupportedException($"Unsupported GeoJSON target type '{typeof(T).Name}'.");
    }

    internal FeatureCollection? ReadFeatureCollectionElement(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("GeoJSON FeatureCollection must be a JSON object.");
        }

        if (!string.Equals(ReadType(root), "FeatureCollection", StringComparison.Ordinal))
        {
            return null;
        }

        if (!root.TryGetProperty("features", out var featuresElement)
            || featuresElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("GeoJSON FeatureCollection must contain a 'features' array.");
        }

        var collection = new FeatureCollection();
        if (ReadBoundingBox(root) is { } bbox)
        {
            collection.BoundingBox = bbox;
        }

        foreach (var item in featuresElement.EnumerateArray())
        {
            var feature = ReadFeatureElement(item)
                ?? throw new JsonException("GeoJSON FeatureCollection contains a null or invalid feature.");
            collection.Add(feature);
        }

        return collection;
    }

    internal Feature? ReadFeatureElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("GeoJSON Feature must be a JSON object.");
        }

        if (!string.Equals(ReadType(element), "Feature", StringComparison.Ordinal))
        {
            return null;
        }

        Geometry? geometry = null;
        if (element.TryGetProperty("geometry", out var geometryElement)
            && geometryElement.ValueKind != JsonValueKind.Null)
        {
            geometry = ReadGeometryElement(geometryElement);
        }

        var feature = new Feature(geometry, ReadProperties(element));
        if (ReadBoundingBox(element) is { } bbox)
        {
            feature.BoundingBox = bbox;
        }

        return feature;
    }

    internal Geometry? ReadGeometryElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object || ReadType(element) is not { } type)
        {
            throw new JsonException("GeoJSON geometry must be an object with a string 'type' property.");
        }

        return type switch
        {
            "Point" => ReadPoint(RequireCoordinates(element)),
            "LineString" => ReadLineString(RequireCoordinates(element)),
            "Polygon" => ReadPolygon(RequireCoordinates(element)),
            "MultiPoint" => ReadMultiPoint(RequireCoordinates(element)),
            "MultiLineString" => ReadMultiLineString(RequireCoordinates(element)),
            "MultiPolygon" => ReadMultiPolygon(RequireCoordinates(element)),
            "GeometryCollection" => ReadGeometryCollection(element),
            _ => throw new JsonException($"Unsupported GeoJSON geometry type '{type}'."),
        };
    }

    private Point ReadPoint(JsonElement coordinates)
    {
        if (coordinates.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("GeoJSON Point coordinates must be an array.");
        }

        return coordinates.GetArrayLength() == 0
            ? _factory.CreatePoint()
            : _factory.CreatePoint(ReadPosition(coordinates));
    }

    private LineString ReadLineString(JsonElement coordinates)
    {
        var points = ReadPositions(coordinates);
        return points.Length == 0 ? _factory.CreateLineString() : _factory.CreateLineString(points);
    }

    private Polygon ReadPolygon(JsonElement coordinates)
    {
        if (coordinates.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("GeoJSON Polygon coordinates must be an array.");
        }

        var ringCount = coordinates.GetArrayLength();
        if (ringCount == 0)
        {
            return _factory.CreatePolygon();
        }

        LinearRing? shell = null;
        var holes = ringCount > 1 ? new LinearRing[ringCount - 1] : Array.Empty<LinearRing>();
        var index = 0;
        foreach (var ringElement in coordinates.EnumerateArray())
        {
            var ring = _factory.CreateLinearRing(ReadPositions(ringElement));
            if (index == 0)
            {
                shell = ring;
            }
            else
            {
                holes[index - 1] = ring;
            }

            index++;
        }

        return _factory.CreatePolygon(shell, holes);
    }

    private MultiPoint ReadMultiPoint(JsonElement coordinates)
    {
        var points = new Point[coordinates.GetArrayLength()];
        var index = 0;
        foreach (var pos in coordinates.EnumerateArray())
        {
            points[index++] = ReadPoint(pos);
        }

        return _factory.CreateMultiPoint(points);
    }

    private MultiLineString ReadMultiLineString(JsonElement coordinates)
    {
        var lines = new LineString[coordinates.GetArrayLength()];
        var index = 0;
        foreach (var line in coordinates.EnumerateArray())
        {
            lines[index++] = ReadLineString(line);
        }

        return _factory.CreateMultiLineString(lines);
    }

    private MultiPolygon ReadMultiPolygon(JsonElement coordinates)
    {
        var polygons = new Polygon[coordinates.GetArrayLength()];
        var index = 0;
        foreach (var poly in coordinates.EnumerateArray())
        {
            polygons[index++] = ReadPolygon(poly);
        }

        return _factory.CreateMultiPolygon(polygons);
    }

    private GeometryCollection ReadGeometryCollection(JsonElement element)
    {
        if (!element.TryGetProperty("geometries", out var geometriesElement)
            || geometriesElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("GeoJSON GeometryCollection must contain a 'geometries' array.");
        }

        var geometries = new List<Geometry>(geometriesElement.GetArrayLength());
        foreach (var child in geometriesElement.EnumerateArray())
        {
            var parsed = ReadGeometryElement(child);
            if (parsed is not null)
            {
                geometries.Add(parsed);
            }
        }

        return _factory.CreateGeometryCollection(geometries.ToArray());
    }

    private static Coordinate[] ReadPositions(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("GeoJSON coordinate list must be an array.");
        }

        var result = new Coordinate[array.GetArrayLength()];
        var index = 0;
        foreach (var position in array.EnumerateArray())
        {
            result[index++] = ReadPosition(position);
        }

        return result;
    }

    private static Coordinate ReadPosition(JsonElement position)
    {
        if (position.ValueKind != JsonValueKind.Array || position.GetArrayLength() < 2)
        {
            throw new JsonException("GeoJSON position must be an array with at least 2 ordinates.");
        }

        var x = ReadFiniteNumber(position[0]);
        var y = ReadFiniteNumber(position[1]);
        if (position.GetArrayLength() >= 3 && position[2].ValueKind == JsonValueKind.Number)
        {
            return new CoordinateZ(x, y, ReadFiniteNumber(position[2]));
        }

        return new Coordinate(x, y);
    }

    private static double ReadFiniteNumber(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number)
        {
            throw new JsonException("GeoJSON coordinate ordinate must be a number.");
        }

        var value = element.GetDouble();
        return double.IsFinite(value)
            ? value
            : throw new JsonException("GeoJSON coordinate ordinate must be finite.");
    }

    private static JsonElement RequireCoordinates(JsonElement element)
        => element.TryGetProperty("coordinates", out var coordinates) && coordinates.ValueKind == JsonValueKind.Array
            ? coordinates
            : throw new JsonException("GeoJSON geometry must contain a 'coordinates' array.");

    private static AttributesTable ReadProperties(JsonElement featureElement)
    {
        var attributes = new AttributesTable();
        if (featureElement.TryGetProperty("properties", out var propertiesElement)
            && propertiesElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in propertiesElement.EnumerateObject())
            {
                attributes.Add(property.Name, ReadAttributeValue(property.Value));
            }
        }
        else if (propertiesElement.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw new JsonException("GeoJSON Feature 'properties' must be an object or null.");
        }

        if (featureElement.TryGetProperty("id", out var idElement)
            && idElement.ValueKind != JsonValueKind.Null
            && !attributes.Exists("id"))
        {
            attributes.Add("id", ReadAttributeValue(idElement));
        }

        return attributes;
    }

    private static object? ReadAttributeValue(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetInt64(out var int64Value) ? (object)int64Value : element.GetDouble();
        }

        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Object => ReadObjectAttribute(element),
            JsonValueKind.Array => ReadArrayAttribute(element),
            _ => element.Clone(),
        };
    }

    private static Dictionary<string, object?> ReadObjectAttribute(JsonElement element)
    {
        var nested = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            nested[property.Name] = ReadAttributeValue(property.Value);
        }

        return nested;
    }

    private static object?[] ReadArrayAttribute(JsonElement element)
    {
        var items = new object?[element.GetArrayLength()];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            items[index++] = ReadAttributeValue(item);
        }

        return items;
    }

    private static string? ReadType(JsonElement element)
        => element.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

    private static Envelope? ReadBoundingBox(JsonElement element)
    {
        if (!element.TryGetProperty("bbox", out var bboxElement) || bboxElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var len = bboxElement.GetArrayLength();
        if (len is not (4 or 6))
        {
            return null;
        }

        var maxOffset = len == 4 ? 2 : 3;
        return new Envelope(
            ReadFiniteNumber(bboxElement[0]),
            ReadFiniteNumber(bboxElement[maxOffset]),
            ReadFiniteNumber(bboxElement[1]),
            ReadFiniteNumber(bboxElement[maxOffset + 1]));
    }
}
