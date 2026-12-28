// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal static class FeatureCollectionArtifact
{
    public const string DataUriPrefix = "data:application/geo+json;base64,";

    private const int UnknownSrid = 0;
    private const int Wgs84Srid = 4326;

    // The base64 length is checked before decoding so an over-limit payload is rejected without allocating the decoded buffer.
    public static bool TryParseDataUri(
        string? value,
        out FeatureCollection features,
        out string error,
        long maxDecodedBytes = long.MaxValue)
    {
        features = new FeatureCollection();
        error = "";

        if (string.IsNullOrWhiteSpace(value))
        {
            error = "value is missing or empty";
            return false;
        }

        if (!value.StartsWith(DataUriPrefix, StringComparison.Ordinal))
        {
            error = $"value must be a '{DataUriPrefix}' data URI";
            return false;
        }

        var payload = value[DataUriPrefix.Length..];

        // Guard against over-limit inputs before allocating the full decoded buffer.
        // Base64 encodes 3 bytes as 4 characters, so payload.Length * 3 / 4 is an
        // upper bound on the decoded byte count (padding may shorten it slightly).
        if (maxDecodedBytes < long.MaxValue && (long)payload.Length > maxDecodedBytes / 3L * 4L + 4L)
        {
            error = $"data URI payload exceeds the configured size limit ({maxDecodedBytes} bytes decoded)";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            error = "data URI payload is not valid base64";
            return false;
        }

        if (bytes.Length == 0)
        {
            error = "data URI payload decoded to zero bytes";
            return false;
        }

        if (maxDecodedBytes < long.MaxValue && bytes.Length > maxDecodedBytes)
        {
            error = $"data URI payload decoded size {bytes.Length} bytes exceeds the configured size limit ({maxDecodedBytes} bytes)";
            return false;
        }

        return TryParseJson(Encoding.UTF8.GetString(bytes), out features, out error);
    }

    public static bool TryParseJson(
        string? json,
        out FeatureCollection features,
        out string error)
    {
        features = new FeatureCollection();
        error = "";

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "GeoJSON document is missing or empty";
            return false;
        }

        try
        {
            var parsed = ReadLabelledFeatureCollection(json);
            if (parsed is null)
            {
                error = "GeoJSON document did not parse to a FeatureCollection";
                return false;
            }

            features = parsed;
            return true;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException
            or ArgumentException
            or FormatException
            or InvalidDataException)
        {
            error = $"GeoJSON document could not be parsed ({ex.GetType().Name})";
            return false;
        }
    }

    private static FeatureCollection? ReadLabelledFeatureCollection(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var root = document.RootElement;
        var frame = ReadJsonFrame(root);
        var parsed = GeoJsonArtifactCodec.CreateReader(frame.Srid).ReadFeatureCollectionElement(root);
        if (parsed is not null)
        {
            if (frame.FeatureSrids is { } featureSrids)
            {
                FeatureArtifactFeatureSrids.Apply(parsed, featureSrids);
            }

            FeatureCollectionFidelity.Apply(parsed, root);
        }

        return parsed;
    }

    public static byte[] WriteFeatureCollection(
        IReadOnlyList<IFeature> features,
        string processId,
        IEnumerable<(string Name, object Value)>? extraMembers = null)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(processId);

        var crs = new FeatureArtifactSpatialReferenceAccumulator();
        foreach (var feature in features)
        {
            crs.Add(feature.Geometry);
        }

        var featureWriter = GeoJsonArtifactCodec.CreateWriter();
        using var buffer = new MemoryStream();
        using (var jsonWriter = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            jsonWriter.WriteStartObject();
            jsonWriter.WriteString("type", "FeatureCollection");
            crs.Value.Write(jsonWriter);
            jsonWriter.WriteString("processId", processId);
            jsonWriter.WriteNumber("featureCount", features.Count);

            if (extraMembers is not null)
            {
                foreach (var (name, value) in extraMembers)
                {
                    if (string.Equals(name, FeatureArtifactSpatialReference.MemberName, StringComparison.Ordinal))
                    {
                        throw new ArgumentException(
                            "Extra members cannot replace the producer coordinate frame.", nameof(extraMembers));
                    }

                    WriteJsonMember(jsonWriter, name, value);
                }
            }

            jsonWriter.WritePropertyName("features");
            jsonWriter.WriteStartArray();
            foreach (var feature in features)
            {
                featureWriter.Write(jsonWriter, feature);
            }

            jsonWriter.WriteEndArray();
            if (crs.Value.State == "mixed")
            {
                FeatureArtifactFeatureSrids.Write(jsonWriter, features);
            }

            FeatureCollectionFidelity.Write(jsonWriter, features);
            jsonWriter.WriteEndObject();
        }

        return buffer.ToArray();
    }

    public static string BuildDataUri(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var sb = new StringBuilder(payload.Length * 2 + DataUriPrefix.Length);
        sb.Append(DataUriPrefix);
        sb.Append(Convert.ToBase64String(payload));
        return sb.ToString();
    }

    private static void WriteJsonMember(System.Text.Json.Utf8JsonWriter writer, string name, object value)
    {
        switch (value)
        {
            case int i:
                writer.WriteNumber(name, i);
                break;
            case long l:
                writer.WriteNumber(name, l);
                break;
            case double d:
                writer.WriteNumber(name, d);
                break;
            case bool b:
                writer.WriteBoolean(name, b);
                break;
            case string s:
                writer.WriteString(name, s);
                break;
            default:
                writer.WriteString(name, value?.ToString() ?? string.Empty);
                break;
        }
    }

    private readonly record struct JsonFrame(int Srid, int[]? FeatureSrids = null);

    private static JsonFrame ReadJsonFrame(System.Text.Json.JsonElement root)
    {
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return new JsonFrame(Wgs84Srid);
        }

        // A producer that could not verify its coordinate frame says so; reading it as WGS 84 would mislabel it.
        if (root.TryGetProperty(FeatureArtifactSpatialReference.MemberName, out var spatialRef)
            && spatialRef.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (TryReadPositiveSrid(spatialRef, "srid", out var srid) || TryReadPositiveSrid(spatialRef, "wkid", out srid))
            {
                return new JsonFrame(srid);
            }

            var isMixed = spatialRef.TryGetProperty("state", out var state)
                && state.ValueKind == System.Text.Json.JsonValueKind.String
                && state.ValueEquals("mixed");
            return new JsonFrame(UnknownSrid, isMixed ? FeatureArtifactFeatureSrids.Read(root) : null);
        }

        if (TryReadPositiveSrid(root, "srid", out var topLevelSrid))
        {
            return new JsonFrame(topLevelSrid);
        }

        if (ReadDeclaredCrsSrid(root) is { } crsSrid)
        {
            return new JsonFrame(crsSrid);
        }

        // Plain GeoJSON without a producer frame is RFC 7946 longitude/latitude.
        return new JsonFrame(Wgs84Srid);
    }

    private static int? ReadDeclaredCrsSrid(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("crs", out var crs) || crs.ValueKind == System.Text.Json.JsonValueKind.Null)
        {
            return null;
        }

        string? name = crs.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => crs.GetString(),
            System.Text.Json.JsonValueKind.Object
                when crs.TryGetProperty("properties", out var properties)
                && properties.ValueKind == System.Text.Json.JsonValueKind.Object
                && properties.TryGetProperty("name", out var nameElement)
                && nameElement.ValueKind == System.Text.Json.JsonValueKind.String => nameElement.GetString(),
            _ => null
        };

        return CrsIdentifier.TryParseEpsgCode(name, out var srid) && srid > 0 ? srid : null;
    }

    private static bool TryReadPositiveSrid(System.Text.Json.JsonElement obj, string propertyName, out int srid)
    {
        if (obj.TryGetProperty(propertyName, out var element)
            && element.ValueKind == System.Text.Json.JsonValueKind.Number
            && element.TryGetInt32(out srid)
            && srid > 0)
        {
            return true;
        }

        srid = 0;
        return false;
    }
}
