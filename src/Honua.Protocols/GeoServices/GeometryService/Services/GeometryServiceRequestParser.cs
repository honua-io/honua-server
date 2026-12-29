// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

internal static class GeometryServiceRequestParser
{
    // The body passed the request body limit while it was read.
    public const string PayloadTooLargeError = "The request body is larger than this operation accepts.";

    private static readonly FrozenDictionary<string, double> _unitMultipliers = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
    {
        // String name forms
        ["esriMeters"] = 1.0,
        ["esriSRUnit_Meter"] = 1.0,
        ["esriMillimeters"] = 0.001,
        ["esriSRUnit_Millimeter"] = 0.001,
        ["esriCentimeters"] = 0.01,
        ["esriSRUnit_Centimeter"] = 0.01,
        ["esriDecimeters"] = 0.1,
        ["esriSRUnit_Decimeter"] = 0.1,
        ["esriInches"] = 0.0254,
        ["esriSRUnit_Inch"] = 0.0254,
        ["esriFeet"] = 0.3048,
        ["esriSRUnit_Foot"] = 0.3048,
        ["esriSurveyFeet"] = 0.3048006096012192,
        ["esriSRUnit_SurveyFoot"] = 0.3048006096012192,
        ["esriKilometers"] = 1000.0,
        ["esriSRUnit_Kilometer"] = 1000.0,
        ["esriMiles"] = 1609.344,
        ["esriSRUnit_StatuteMile"] = 1609.344,
        ["esriSurveyMiles"] = 1609.3472186944373,
        ["esriSRUnit_SurveyMile"] = 1609.3472186944373,
        ["esriNauticalMiles"] = 1852.0,
        ["esriSRUnit_NauticalMile"] = 1852.0,
        ["esriYards"] = 0.9144,
        ["esriSRUnit_Yard"] = 0.9144,
        // Numeric codes
        ["9001"] = 1.0,        // meters
        ["9002"] = 0.3048,     // international feet
        ["9003"] = 0.3048006096012192, // survey feet
        ["109008"] = 0.0254,   // inches
        ["109006"] = 0.01,     // centimeters
        ["109007"] = 0.001,    // millimeters
        ["109005"] = 0.1,      // decimeters
        ["9036"] = 1000.0,     // kilometers
        ["9035"] = 1609.3472186944373, // survey miles
        ["9093"] = 1609.344,   // miles
        ["9030"] = 1852.0,     // nautical miles
        ["9096"] = 0.9144,     // yards
    }.ToFrozenDictionary();

    public static async Task<(IReadOnlyDictionary<string, StringValues>? Values, string? Error)> TryReadRequestValuesAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        // GET: use query string
        if (HttpMethods.IsGet(request.Method))
        {
            if (request.Query.Count == 0)
            {
                return (null, "Query string parameters are required.");
            }

            return (ToCaseInsensitiveDictionary(request.Query), null);
        }

        // POST: form-data
        if (request.HasFormContentType)
        {
            return await TryReadFormValuesAsync(request, cancellationToken);
        }

        // POST: JSON body
        if (request.ContentLength is 0)
        {
            return (null, "Request body is required.");
        }

        if (!IsSupportedJsonContentType(request.ContentType))
        {
            var receivedContentType = string.IsNullOrWhiteSpace(request.ContentType)
                ? "(missing)"
                : request.ContentType.Split(';', 2)[0].Trim();
            return (null, GeoServicesRequestValueHelpers.UnsupportedMediaTypeErrorPrefix + receivedContentType);
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, "Invalid request body.");
            }

            var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var converted = ConvertJsonValue(property.Value);
                if (!StringValues.IsNullOrEmpty(converted))
                {
                    values[property.Name] = converted;
                }
            }

            return (values, null);
        }
        catch (JsonException)
        {
            return (null, "Invalid JSON payload.");
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, PayloadTooLargeError);
        }
    }

    private static async Task<(IReadOnlyDictionary<string, StringValues>? Values, string? Error)> TryReadFormValuesAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var form = await request.ReadFormAsync(cancellationToken);
            return (form.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase), null);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, PayloadTooLargeError);
        }
    }

    public static bool TryGetUnsupportedMediaType(string? error, out string? receivedContentType)
        => GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(error, out receivedContentType);

    private static bool IsSupportedJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var mediaType = contentType.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
               (mediaType.StartsWith("application/", StringComparison.OrdinalIgnoreCase) &&
                mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    public static (string[] GeometryJsonStrings, string? GeometryType, string? Error) ParseGeometries(
        string? raw,
        int maxGeometryCount,
        int maxGeometryJsonLength)
    {
        if (maxGeometryCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGeometryCount), "Maximum geometry count must be at least 1.");
        }

        if (maxGeometryJsonLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGeometryJsonLength), "Maximum geometry size must be at least 1 character.");
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return ([], null, "Parameter 'geometries' is required.");
        }

        var pointParts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (TryParsePointList(pointParts, new GeometryArrayBounds(maxGeometryCount, maxGeometryJsonLength)) is { } pointListResult)
        {
            return pointListResult;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            var bounds = new GeometryArrayBounds(maxGeometryCount, maxGeometryJsonLength);

            // GeoServices wrapper: {"geometryType":"...","geometries":[...]}
            if (root.ValueKind == JsonValueKind.Object)
            {
                string? geometryType = null;
                if (root.TryGetProperty("geometryType", out var gtElement) && gtElement.ValueKind == JsonValueKind.String)
                {
                    geometryType = gtElement.GetString();
                }

                if (root.TryGetProperty("geometries", out var geomArray) && geomArray.ValueKind == JsonValueKind.Array)
                {
                    return ExtractGeometryArray(geomArray, geometryType, bounds);
                }

                return ([], geometryType, "Geometry wrapper object must contain a 'geometries' array.");
            }

            // Legacy flat array: [{...},{...}]
            if (root.ValueKind == JsonValueKind.Array)
            {
                return ExtractGeometryArray(root, null, bounds);
            }

            return ([], null, "Parameter 'geometries' must be a JSON object or array.");
        }
        catch (JsonException)
        {
            return ([], null, "Parameter 'geometries' contains invalid JSON.");
        }
    }

    private readonly record struct GeometryArrayBounds(int MaxCount, int MaxJsonLength);

    private static (string[] GeometryJsonStrings, string? GeometryType, string? Error)? TryParsePointList(
        string[] pointParts,
        GeometryArrayBounds bounds)
    {
        if (pointParts.Length < 2 || pointParts.Length % 2 != 0)
        {
            return null;
        }

        var pointCount = pointParts.Length / 2;
        var parsedPoints = new (double X, double Y)[pointCount];
        for (var i = 0; i < pointCount; i++)
        {
            if (ParseFiniteDouble(pointParts[i * 2]) is not { } x ||
                ParseFiniteDouble(pointParts[(i * 2) + 1]) is not { } y)
            {
                return null;
            }

            parsedPoints[i] = (x, y);
        }

        return FormatPointList(parsedPoints, bounds);
    }

    private static double? ParseFiniteDouble(string value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            && double.IsFinite(result)
            ? result
            : null;

    private static (string[] GeometryJsonStrings, string? GeometryType, string? Error) FormatPointList(
        (double X, double Y)[] points,
        GeometryArrayBounds bounds)
    {
        if (points.Length > bounds.MaxCount)
        {
            return ([], "esriGeometryPoint", $"Parameter 'geometries' exceeds the maximum of {bounds.MaxCount} geometries.");
        }

        var geometries = new string[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var pointJson = FormattableString.Invariant($"{{\"x\":{points[i].X:R},\"y\":{points[i].Y:R}}}");
            if (pointJson.Length > bounds.MaxJsonLength)
            {
                return ([], "esriGeometryPoint", $"Geometry at index {i} exceeds the maximum size of {bounds.MaxJsonLength} characters.");
            }

            geometries[i] = pointJson;
        }

        return (geometries, "esriGeometryPoint", null);
    }

    private static (string[] GeometryJsonStrings, string? GeometryType, string? Error) ExtractGeometryArray(
        JsonElement geomArray,
        string? geometryType,
        GeometryArrayBounds bounds)
    {
        var geometryCount = geomArray.GetArrayLength();
        if (geometryCount > bounds.MaxCount)
        {
            return ([], geometryType, $"Parameter 'geometries' exceeds the maximum of {bounds.MaxCount} geometries.");
        }

        // Fail fast so an oversized or hostile geometry stops before processing the rest of the array.
        var geometries = new string[geometryCount];
        var i = 0;
        foreach (var item in geomArray.EnumerateArray())
        {
            var srError = ValidateEmbeddedSpatialReference(item);
            if (srError is not null)
            {
                return ([], geometryType, srError);
            }

            var rawGeometry = item.GetRawText();
            if (rawGeometry.Length > bounds.MaxJsonLength)
            {
                return ([], geometryType, $"Geometry at index {i} exceeds the maximum size of {bounds.MaxJsonLength} characters.");
            }

            geometries[i++] = rawGeometry;
        }

        return (geometries, geometryType, null);
    }

    public static (string? GeometryJson, string? Error) ParseSingleGeometry(
        string? raw,
        string parameterName = "geometry",
        int maxGeometryJsonLength = int.MaxValue)
    {
        if (maxGeometryJsonLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGeometryJsonLength), "Maximum geometry size must be at least 1 character.");
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, $"Parameter '{parameterName}' is required.");
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, $"Parameter '{parameterName}' must be a JSON object.");
            }

            var geometryElement = doc.RootElement;

            // Wrapped form: {"geometryType":"...","geometry":{...}}.
            // Clients may send the operating geometry wrapped; unwrap to the inner geometry.
            if (geometryElement.TryGetProperty("geometryType", out _) &&
                geometryElement.TryGetProperty("geometry", out var innerGeometry))
            {
                if (innerGeometry.ValueKind != JsonValueKind.Object)
                {
                    return (null, $"Parameter '{parameterName}' wrapper must contain a 'geometry' object.");
                }

                geometryElement = innerGeometry;
            }

            var srError = ValidateEmbeddedSpatialReference(geometryElement);
            if (srError is not null)
            {
                return (null, srError);
            }

            var geometryJson = geometryElement.GetRawText();
            if (geometryJson.Length > maxGeometryJsonLength)
            {
                return (null, $"Parameter '{parameterName}' exceeds the maximum size of {maxGeometryJsonLength} characters.");
            }

            return (geometryJson, null);
        }
        catch (JsonException)
        {
            return (null, $"Parameter '{parameterName}' contains invalid JSON.");
        }
    }

    private static string? ValidateEmbeddedSpatialReference(JsonElement geometryElement)
    {
        if (geometryElement.ValueKind != JsonValueKind.Object
            || !geometryElement.TryGetProperty("spatialReference", out var srElement)
            || srElement.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (srElement.ValueKind != JsonValueKind.Object)
        {
            return "Geometry 'spatialReference' must be a JSON object.";
        }

        return ValidateSpatialReferenceProperties(srElement);
    }

    private static string? ValidateSpatialReferenceProperties(JsonElement srElement)
    {
        foreach (var property in srElement.EnumerateObject())
        {
            var error = ValidateSpatialReferenceProperty(property);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    private static string? ValidateSpatialReferenceProperty(JsonProperty property)
    {
        if (property.Value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (IsWkidProperty(property.Name))
        {
            return IsValidWkidElement(property.Value)
                ? null
                : "Geometry 'spatialReference' WKID must be a non-negative integer.";
        }

        if (string.Equals(property.Name, "wkt", StringComparison.OrdinalIgnoreCase))
        {
            return property.Value.ValueKind == JsonValueKind.String
                && IsValidEmbeddedWkt(property.Value.GetString())
                ? null
                : "Geometry 'spatialReference' WKT is invalid.";
        }

        if (string.Equals(property.Name, "name", StringComparison.OrdinalIgnoreCase))
        {
            return property.Value.ValueKind == JsonValueKind.String
                && IsValidEmbeddedName(property.Value.GetString())
                ? null
                : "Geometry 'spatialReference' name is invalid.";
        }

        return null;
    }

    private static bool IsWkidProperty(string name)
        => string.Equals(name, "wkid", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "latestWkid", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "vcsWkid", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "latestVcsWkid", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidWkidElement(JsonElement element)
        => element.ValueKind == JsonValueKind.Number
           && element.TryGetInt32(out var wkid)
           && wkid >= 0;

    private static bool IsValidEmbeddedWkt(string? wkt)
        => string.IsNullOrWhiteSpace(wkt) || SpatialReferenceResolver.IsStructurallyValidWkt(wkt);

    private static bool IsValidEmbeddedName(string? name)
        => string.IsNullOrWhiteSpace(name) || SpatialReferenceHelpers.TryParseSrid(name).HasValue;

    public static double GetUnitMultiplier(string? unit)
    {
        if (string.IsNullOrEmpty(unit))
        {
            return 1.0;
        }

        if (_unitMultipliers.TryGetValue(unit, out var multiplier))
        {
            return multiplier;
        }

        throw new ArgumentException($"Unsupported unit '{unit}'.", nameof(unit));
    }

    public static (double[] Values, string? Error) ParseDoubleArray(string? raw, int maxValues = int.MaxValue)
    {
        if (maxValues < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxValues), "Maximum values must be at least 1.");
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return ([], null);
        }

        // Try JSON array first
        if (raw.TrimStart().StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var length = doc.RootElement.GetArrayLength();
                    if (length > maxValues)
                    {
                        return ([], $"Parameter 'distances' exceeds the maximum of {maxValues} values.");
                    }

                    var values = new double[length];
                    var i = 0;
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var d) || !double.IsFinite(d))
                        {
                            return ([], $"Invalid number in distances array at index {i}.");
                        }

                        values[i++] = d;
                    }

                    return (values, null);
                }
            }
            catch (JsonException)
            {
                return ([], "Invalid JSON in distances parameter.");
            }
        }

        // Comma-separated
        var parts = raw.Split(',');
        if (parts.Length > maxValues)
        {
            return ([], $"Parameter 'distances' exceeds the maximum of {maxValues} values.");
        }

        var result = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i].Trim(), CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d))
            {
                return ([], $"Invalid number in distances: '{parts[i].Trim()}'.");
            }

            result[i] = d;
        }

        return (result, null);
    }

    public static bool ParseBool(string? raw)
    {
        var trimmed = raw?.Trim();
        return string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "1", StringComparison.Ordinal);
    }

    public static string? ValidateFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return null; // default to json
        }

        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return $"Format '{format}' is not supported. Only 'json' is supported.";
    }

    private static StringValues ConvertJsonValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Array => new StringValues(element.GetRawText()),
            JsonValueKind.String => new StringValues(element.GetString() ?? string.Empty),
            JsonValueKind.Number => new StringValues(element.ToString()),
            JsonValueKind.True => new StringValues("true"),
            JsonValueKind.False => new StringValues("false"),
            JsonValueKind.Object => new StringValues(element.GetRawText()),
            _ => StringValues.Empty
        };
    }

    private static Dictionary<string, StringValues> ToCaseInsensitiveDictionary(IQueryCollection values)
    {
        if (values.Count == 0)
        {
            return new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        }

        return values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    public static string? GetValue(IReadOnlyDictionary<string, StringValues> values, string key)
    {
        return values.TryGetValue(key, out var raw) ? raw.ToString() : null;
    }
}
