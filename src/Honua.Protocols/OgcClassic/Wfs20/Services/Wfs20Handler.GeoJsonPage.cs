// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct GeoJsonPageFormat(string ContentType, string IdPrefix, GeoJsonNamedCrs? Crs);

    // Unknown totals carry neither numberMatched nor paging links.
    private PooledUtf8ContentResult WriteUnknownCountJsonPage(
        ImmutableArray<Feature> features,
        GeoJsonFeatureBuildOptions options,
        GeoJsonPageFormat format)
    {
        var properties = new GeoJsonFeatureBaseBuilder.PropertyWritePlan(options.Schema!, options);
        var members = new OgcGeoJsonMemberWriter
        {
            AxisOrder = AxisOrder.EastNorth,
            GeometryServices = _geometryServices,
            GeometryType = OgcClassicJsonContext.Default.SimpleGeoJsonGeometry,
            ValueType = OgcClassicJsonContext.Default.Object
        };
        PooledByteBuffer? buffer = new PooledByteBuffer();
        try
        {
            using (var writer = new Utf8JsonWriter((IBufferWriter<byte>)buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("type", "FeatureCollection");
                writer.WriteStartArray("features");
                foreach (var feature in features)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "Feature");
                    writer.WriteString("id", BuildFeatureId(format.IdPrefix, feature.Id));
                    members.Write(writer, feature, properties);
                    writer.WriteEndObject();
                }
                WriteGeoJsonPageFooter(writer, features.Length, format.Crs);
            }

            var result = new PooledUtf8ContentResult(buffer, format.ContentType);
            buffer = null; // The result owns the buffer until the response is sent.
            return result;
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    private static void WriteGeoJsonPageFooter(Utf8JsonWriter writer, int count, GeoJsonNamedCrs? crs)
    {
        writer.WriteEndArray();
        writer.WriteNumber("numberReturned", count);
        writer.WriteString("timeStamp", OgcTimestampFormatter.Format(DateTimeOffset.UtcNow));
        if (crs is not null)
        {
            writer.WritePropertyName("crs");
            JsonSerializer.Serialize(writer, crs, OgcClassicJsonContext.Default.GeoJsonNamedCrs);
        }
        writer.WriteEndObject();
    }
}
