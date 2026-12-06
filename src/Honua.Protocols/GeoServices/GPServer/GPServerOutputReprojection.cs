// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Geometries;
using Honua.Infrastructure.Rendering;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Protocols.GeoServices.GPServer;

internal static class GPServerOutputReprojection
{
    private const string GeoJsonDataUriPrefix = "data:application/geo+json;base64,";

    private static GeoJsonArtifactWriter SharedWriter => GeoJsonArtifactCodec.SharedWriter;

    internal readonly record struct ReprojectionOutcome(
        bool Reprojected,
        string? Value,
        string? CapabilityMessage);

    public static bool IsTransformSupported(int fromSrid, int toSrid)
    {
        if (fromSrid <= 0 || toSrid <= 0)
        {
            return false;
        }

        if (fromSrid == toSrid)
        {
            return true;
        }

        if (SpatialReferenceExtensions.IsWebMercatorSrid(fromSrid) && SpatialReferenceExtensions.IsWebMercatorSrid(toSrid))
        {
            return true;
        }

        if (fromSrid == 4326 && SpatialReferenceExtensions.IsWebMercatorSrid(toSrid))
        {
            return true;
        }

        if (SpatialReferenceExtensions.IsWebMercatorSrid(fromSrid) && toSrid == 4326)
        {
            return true;
        }

        return false;
    }

    internal readonly record struct GeoJsonReprojectionRequest
    {
        public string? Value { get; init; }
        public required int FromSrid { get; init; }
        public required int OutSrid { get; init; }
        public ILogger? Logger { get; init; }
    }

    public static ReprojectionOutcome TryReprojectGeoJsonValue(
        string? value,
        int fromSrid,
        int outSrid)
        => TryReprojectGeoJsonValue(new GeoJsonReprojectionRequest
        {
            Value = value,
            FromSrid = fromSrid,
            OutSrid = outSrid
        });

    public static ReprojectionOutcome TryReprojectGeoJsonValue(GeoJsonReprojectionRequest request)
    {
        request = request with { FromSrid = ReadVerifiedSourceSrid(request.Value) ?? request.FromSrid };
        if (ValidateReprojectionRequest(request) is { } earlyOutcome)
        {
            return earlyOutcome;
        }

        return DecodeAndReprojectGeoJson(request);
    }

    // The coordinates are in the CRS the producer verified; the job's working spatial reference only
    // stands in when the output carries no verified frame.
    private static int? ReadVerifiedSourceSrid(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(GeoJsonDataUriPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(value[GeoJsonDataUriPrefix.Length..]));
            return FeatureArtifactSpatialReference.ReadOrUnknown(document.RootElement) is { State: "known", Srid: { } srid }
                ? srid
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private static ReprojectionOutcome? ValidateReprojectionRequest(GeoJsonReprojectionRequest request)
    {
        var (value, fromSrid, outSrid) = (request.Value, request.FromSrid, request.OutSrid);
        if (string.IsNullOrEmpty(value) || !value.StartsWith(GeoJsonDataUriPrefix, StringComparison.Ordinal))
        {
            return new ReprojectionOutcome(false, value,
                $"env:outSR={outSrid} could not be applied: this task's output is not a reprojectable " +
                "GeoJSON geometry. Omit env:outSR or use geometry.project for reprojection.");
        }

        if (fromSrid <= 0)
        {
            return new ReprojectionOutcome(false, value,
                $"env:outSR={outSrid} could not be applied: the input spatial reference is unknown. " +
                "Provide 'srid' (or an esriGeometry with a spatialReference) so the output can be reprojected.");
        }

        if (fromSrid == outSrid)
        {
            return new ReprojectionOutcome(true, value, null);
        }

        if (!IsTransformSupported(fromSrid, outSrid))
        {
            return new ReprojectionOutcome(false, value,
                $"env:outSR={outSrid} is not supported for the in-memory transform path from SRID {fromSrid}. " +
                "Supported pairs: identity, Web Mercator aliases (3857/900913/102100/102113/3785), and " +
                "WGS 84 (4326) <-> Web Mercator. Datum-shift pairs requiring ST_Transform are not yet supported.");
        }

        return null;
    }

    private static ReprojectionOutcome DecodeAndReprojectGeoJson(GeoJsonReprojectionRequest request)
    {
        string featureJson;
        try
        {
            var base64 = request.Value!.AsSpan(GeoJsonDataUriPrefix.Length);
            featureJson = Encoding.UTF8.GetString(Convert.FromBase64String(base64.ToString()));
        }
        catch (FormatException)
        {
            return new ReprojectionOutcome(
                Reprojected: false,
                Value: request.Value,
                CapabilityMessage: $"env:outSR={request.OutSrid} could not be applied: output payload is not valid base64 GeoJSON.");
        }

        try
        {
            var rewritten = ReprojectFeatureJson(featureJson, request.FromSrid, request.OutSrid);
            var encoded = GeoJsonDataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(rewritten));
            return new ReprojectionOutcome(Reprojected: true, Value: encoded, CapabilityMessage: null);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            if (request.Logger is not null)
            {
                GPServerLog.OutputReprojectionFailed(request.Logger, request.FromSrid, request.OutSrid, ex);
            }

            return new ReprojectionOutcome(
                Reprojected: false,
                Value: request.Value,
                CapabilityMessage: $"env:outSR={request.OutSrid} could not be applied: output geometry could not be reprojected.");
        }
    }

    // Polygon rings in a non-reprojected GeoJSON data URI are normalized to the RFC 7946 right-hand rule so that path matches the winding the reprojected path already emits.
    public static string? NormalizeGeoJsonWinding(string? value)
    {
        if (string.IsNullOrEmpty(value) ||
            !value.StartsWith(GeoJsonDataUriPrefix, StringComparison.Ordinal))
        {
            return value;
        }

        string featureJson;
        try
        {
            var base64 = value.AsSpan(GeoJsonDataUriPrefix.Length);
            featureJson = Encoding.UTF8.GetString(Convert.FromBase64String(base64.ToString()));
        }
        catch (FormatException)
        {
            return value;
        }

        try
        {
            using var doc = JsonDocument.Parse(featureJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return value;
            }

            var geoJsonReader = GeoJsonArtifactCodec.CreateReader();
            string rewritten;

            // Check "geometry" before "features" so a Feature carrying a "features" foreign
            // member is still treated as a single Feature.
            if (root.TryGetProperty("geometry", out var geometryElement) &&
                geometryElement.ValueKind == JsonValueKind.Object)
            {
                var geometryJson = TryNormalizeGeometryJson(geoJsonReader, geometryElement);
                if (geometryJson is null)
                {
                    // Already correctly wound (or unparseable); keep the original bytes untouched.
                    return value;
                }

                rewritten = SpliceGeometry(root, geometryJson);
            }
            else if (root.TryGetProperty("features", out var featuresElement) &&
                     featuresElement.ValueKind == JsonValueKind.Array)
            {
                var normalizedGeometryJson = NormalizeFeatureGeometries(geoJsonReader, featuresElement);
                if (normalizedGeometryJson is null)
                {
                    return value;
                }

                rewritten = SpliceFeatureCollection(root, normalizedGeometryJson);
            }
            else
            {
                return value;
            }

            return GeoJsonDataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(rewritten));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            return value;
        }
    }

    private static string? TryNormalizeGeometryJson(GeoJsonArtifactReader geoJsonReader, JsonElement geometryElement)
    {
        var geometry = geoJsonReader.Read<Geometry>(geometryElement.GetRawText());
        if (geometry is null || geometry.IsEmpty)
        {
            return null;
        }

        var normalized = RingWindingNormalizer.NormalizeToRightHandRule(geometry);
        return ReferenceEquals(normalized, geometry) ? null : SharedWriter.Write(normalized);
    }

    private static string?[]? NormalizeFeatureGeometries(GeoJsonArtifactReader geoJsonReader, JsonElement featuresElement)
    {
        string?[]? normalized = null;
        var index = 0;
        foreach (var feature in featuresElement.EnumerateArray())
        {
            if (feature.ValueKind == JsonValueKind.Object &&
                feature.TryGetProperty("geometry", out var geometryElement) &&
                geometryElement.ValueKind == JsonValueKind.Object)
            {
                var geometryJson = TryNormalizeGeometryJson(geoJsonReader, geometryElement);
                if (geometryJson is not null)
                {
                    normalized ??= new string?[featuresElement.GetArrayLength()];
                    normalized[index] = geometryJson;
                }
            }

            index++;
        }

        return normalized;
    }

    private static string ReprojectFeatureJson(string featureJson, int fromSrid, int toSrid)
    {
        using var doc = JsonDocument.Parse(featureJson);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("GeoJSON output must be a JSON object.");
        }

        var reader = GeoJsonArtifactCodec.CreateReader();

        if (root.TryGetProperty("type", out var typeElement) &&
            typeElement.ValueKind == JsonValueKind.String &&
            string.Equals(typeElement.GetString(), "FeatureCollection", StringComparison.Ordinal) &&
            root.TryGetProperty("features", out var featuresElement) &&
            featuresElement.ValueKind == JsonValueKind.Array)
        {
            var reprojectedGeometries = new string?[featuresElement.GetArrayLength()];
            var index = 0;
            foreach (var feature in featuresElement.EnumerateArray())
            {
                if (feature.ValueKind == JsonValueKind.Object &&
                    feature.TryGetProperty("geometry", out var featureGeometryElement) &&
                    featureGeometryElement.ValueKind == JsonValueKind.Object)
                {
                    reprojectedGeometries[index] = ReprojectGeometryElementToJson(reader, featureGeometryElement, fromSrid, toSrid);
                }

                index++;
            }

            return SpliceFeatureCollection(root, reprojectedGeometries, toSrid);
        }

        if (!root.TryGetProperty("geometry", out var geometryElement) ||
            geometryElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("GeoJSON output does not contain a geometry object.");
        }

        var geometryJson = ReprojectGeometryElementToJson(reader, geometryElement, fromSrid, toSrid);
        return SpliceGeometry(root, geometryJson, toSrid);
    }

    private static string ReprojectGeometryElementToJson(
        GeoJsonArtifactReader reader,
        JsonElement geometryElement,
        int fromSrid,
        int toSrid)
    {
        var geometry = reader.Read<Geometry>(geometryElement.GetRawText());
        if (geometry is null || geometry.IsEmpty)
        {
            throw new ArgumentException("GeoJSON output geometry is empty.");
        }

        var reprojected =
            fromSrid == toSrid ||
            (SpatialReferenceExtensions.IsWebMercatorSrid(fromSrid) && SpatialReferenceExtensions.IsWebMercatorSrid(toSrid))
                ? geometry.Copy()
                : ReprojectInMemory(geometry, fromSrid, toSrid);

        reprojected.SRID = toSrid;
        return SharedWriter.Write(RingWindingNormalizer.NormalizeToRightHandRule(reprojected));
    }

    // Re-emits a GeoJSON Feature object, replacing its "geometry" member with pre-serialized
    // geometry JSON and preserving all other members (id, properties, bbox, foreign members).
    private static string SpliceGeometry(JsonElement root, string geometryJson, int? targetSrid = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteObjectWithGeometry(writer, root, geometryJson, targetSrid);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Re-emits a GeoJSON FeatureCollection object, replacing the "geometry" member of each
    // feature whose index carries replacement JSON and preserving every other member verbatim.
    private static string SpliceFeatureCollection(JsonElement root, string?[] normalizedGeometryJson, int? targetSrid = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, "features", StringComparison.Ordinal) &&
                    property.Value.ValueKind == JsonValueKind.Array)
                {
                    writer.WritePropertyName("features");
                    writer.WriteStartArray();
                    var index = 0;
                    foreach (var feature in property.Value.EnumerateArray())
                    {
                        var geometryJson = index < normalizedGeometryJson.Length
                            ? normalizedGeometryJson[index]
                            : null;
                        if (geometryJson is null)
                        {
                            feature.WriteTo(writer);
                        }
                        else
                        {
                            WriteObjectWithGeometry(writer, feature, geometryJson, targetSrid);
                        }

                        index++;
                    }

                    writer.WriteEndArray();
                }
                else if (targetSrid is > 0 &&
                         string.Equals(property.Name, FeatureArtifactSpatialReference.MemberName, StringComparison.Ordinal) &&
                         property.Value.ValueKind == JsonValueKind.Object)
                {
                    WriteUpdatedSpatialReference(writer, property.Value, targetSrid.Value);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Writes one JSON object, replacing its "geometry" member with pre-serialized geometry JSON
    // and preserving all other members (id, properties, bbox, foreign members).
    private static void WriteObjectWithGeometry(Utf8JsonWriter writer, JsonElement obj, string geometryJson, int? targetSrid = null)
    {
        writer.WriteStartObject();
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, "geometry", StringComparison.Ordinal))
            {
                writer.WritePropertyName("geometry");
                using var geometryDoc = JsonDocument.Parse(geometryJson);
                geometryDoc.RootElement.WriteTo(writer);
            }
            else if (targetSrid is > 0 &&
                     string.Equals(property.Name, FeatureArtifactSpatialReference.MemberName, StringComparison.Ordinal) &&
                     property.Value.ValueKind == JsonValueKind.Object)
            {
                WriteUpdatedSpatialReference(writer, property.Value, targetSrid.Value);
            }
            else
            {
                property.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteUpdatedSpatialReference(Utf8JsonWriter writer, JsonElement srObject, int targetSrid)
    {
        writer.WritePropertyName(FeatureArtifactSpatialReference.MemberName);
        writer.WriteStartObject();

        var wroteSrid = false;
        foreach (var srProp in srObject.EnumerateObject())
        {
            if (string.Equals(srProp.Name, "state", StringComparison.Ordinal))
            {
                writer.WriteString("state", "known");
            }
            else if (string.Equals(srProp.Name, "srid", StringComparison.Ordinal))
            {
                writer.WriteNumber("srid", targetSrid);
                wroteSrid = true;
            }
            else if (string.Equals(srProp.Name, "wkid", StringComparison.Ordinal))
            {
                writer.WriteNumber("wkid", targetSrid);
            }
            else if (string.Equals(srProp.Name, "latestWkid", StringComparison.Ordinal))
            {
                writer.WriteNumber("latestWkid", targetSrid);
            }
            else
            {
                srProp.WriteTo(writer);
            }
        }

        if (!wroteSrid)
        {
            writer.WriteNumber("srid", targetSrid);
        }

        writer.WriteEndObject();
    }

    private static Geometry ReprojectInMemory(Geometry source, int fromSrid, int toSrid)
    {
        var editor = new GeometryEditor(source.Factory);
        return editor.Edit(source, new SridCoordinateOperation(fromSrid, toSrid));
    }

    // Named distinctly from its NTS base class (GeometryEditor.CoordinateOperation) to
    // avoid a same-name subclass shadowing its base type; this is NTS's designated
    // extension point for GeometryEditor coordinate transforms.
    private sealed class SridCoordinateOperation(int fromSrid, int toSrid) : GeometryEditor.CoordinateOperation
    {
        public override Coordinate[] Edit(Coordinate[] coordinates, Geometry geometry)
        {
            ArgumentNullException.ThrowIfNull(coordinates);
            var transformed = new Coordinate[coordinates.Length];
            for (var i = 0; i < coordinates.Length; i++)
            {
                var original = coordinates[i];
                var (x, y) = CoordinateTransformer.TransformPoint(original.X, original.Y, fromSrid, toSrid);

                // Copy the source coordinate to preserve its runtime dimension
                // (CoordinateZ / CoordinateM / CoordinateZM) and only overwrite the
                // horizontal ordinates; rebuilding a bare Coordinate would silently
                // drop Z/M through the transformed sequence.
                var projected = original.Copy();
                projected.X = x;
                projected.Y = y;
                transformed[i] = projected;
            }

            return transformed;
        }
    }
}
