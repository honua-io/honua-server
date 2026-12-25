// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Geometries;
using Honua.Infrastructure.Services;
using NetTopologySuite.IO;

namespace Honua.Infrastructure.Events;

internal static partial class FeatureChangeEventEnrichment
{
    // GeoJsonWriter must not be shared across threads; a thread-static instance reuses one writer
    // per thread and avoids allocating one per enriched feature (mirrors WkbReaderCache).
    [ThreadStatic]
    private static GeoJsonWriter? _geoJsonWriter;

    public static (double[]? GeometryEnvelope, string? PropertiesJson) FromFeature(Feature? feature)
    {
        var enrichment = FromFeatureSnapshot(feature);
        return (enrichment.GeometryEnvelope, enrichment.PropertiesJson);
    }

    // WKB written without an SRID still needs the layer CRS, or the GeoJSON is dropped even when that CRS is known.
    public static FeatureChangeEventEnrichmentResult FromFeatureSnapshot(
        Feature? feature,
        int? fallbackSrid = null,
        ILogger? logger = null)
    {
        if (feature is null)
        {
            return default;
        }

        var (envelope, geometryJson, geometrySrid) = ExtractGeometry(feature.Value.Geometry, fallbackSrid);
        var propertiesJson = SerializeAttributes(feature.Value.Attributes, logger);
        return new FeatureChangeEventEnrichmentResult(envelope, propertiesJson, geometryJson, geometrySrid);
    }

    // A geometry read back from the change log as EWKB, which carries its SRID.
    public static (double[]? Envelope, string? GeometryJson, int? Srid) FromWkb(byte[]? wkb)
        => ExtractGeometry(wkb, fallbackSrid: null);

    private static (double[]? Envelope, string? GeometryJson, int? Srid) ExtractGeometry(byte[]? wkb, int? fallbackSrid)
    {
        if (wkb is null || wkb.Length == 0)
        {
            return (null, null, null);
        }

        try
        {
            var reader = WkbReaderCache.Get();
            var geometry = reader.Read(wkb);
            if (geometry is null || geometry.IsEmpty)
            {
                return (null, null, null);
            }

            var env = geometry.EnvelopeInternal;
            // Geodesy invariant: never emit geometry coordinates without CRS metadata.
            // Prefer the SRID written into the WKB; otherwise fall back to the layer
            // SRID provided by the caller (gRPC/WFS mutation paths whose default
            // GeometryWkbWriter does not embed SRID). The envelope is retained for
            // broadcast-time bbox filter evaluation, which compares against the
            // subscription bbox already projected into the layer's storage CRS.
            var srid = geometry.SRID > 0
                ? geometry.SRID
                : fallbackSrid is > 0 ? fallbackSrid : null;
            var geometryJson = srid.HasValue
                ? RingWindingNormalizer.WriteGeoJson(_geoJsonWriter ??= GeoJsonWriters.Create(), geometry)
                : null;
            return ([env.MinX, env.MinY, env.MaxX, env.MaxY], geometryJson, srid);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Invalid WKB — skip enrichment rather than failing the write.
            return (null, null, null);
        }
    }

    private static string? SerializeAttributes(ImmutableDictionary<string, object?>? attributes, ILogger? logger)
    {
        if (attributes is null || attributes.Count == 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Serialize(attributes, FeatureChangeEventEnrichmentJsonContext.Default.ImmutableDictionaryStringObject);
        }
        catch (Exception caughtException) when (caughtException is NotSupportedException or JsonException or ArgumentException or InvalidOperationException)
        {
            // Unsupported runtime attribute value — skip enrichment rather than failing the write.
            if (logger is not null)
            {
                LogAttributeSerializationFailed(logger, caughtException);
            }

            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Feature change event attribute serialization failed; omitting PropertiesJson.")]
    private static partial void LogAttributeSerializationFailed(ILogger logger, Exception exception);
}

internal readonly record struct FeatureChangeEventEnrichmentResult(
    double[]? GeometryEnvelope,
    string? PropertiesJson,
    string? GeometryJson,
    int? GeometrySrid);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(
    PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ImmutableDictionary<string, object?>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AotFeatureAttributeTypes))]
[System.Text.Json.Serialization.JsonSerializable(typeof(bool[]))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TimeSpan))]
internal sealed partial class FeatureChangeEventEnrichmentJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
