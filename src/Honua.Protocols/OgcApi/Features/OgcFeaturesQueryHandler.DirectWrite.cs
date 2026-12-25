// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler
{
    internal enum FeatureIdFormat
    {
        AsProvided,
        StringOrInteger
    }

    internal sealed class DirectFeaturePayloadContext
    {
        public required MetadataV2Object Resource { get; init; }
        public required AxisOrder AxisOrder { get; init; }
        public required OgcFeaturesGeometryServices GeometryServices { get; init; }
        public ImmutableHashSet<string>? ProjectedProperties { get; init; }
        public ImmutableArray<Link> Links { get; init; }
        public long? NumberMatched { get; init; }
        public FeatureIdFormat IdFormat { get; init; }
        public OgcFeatureLinkTemplate? LinkTemplate { get; init; }
        public GeoJsonFeatureBaseBuilder.PreparedSchema? Schema { get; init; }
        internal OgcExposedFieldMapping? ExposedFields { get; init; }
    }

    private sealed class DirectFeatureWritePlan
    {
        public FeatureIdFormat IdFormat { get; init; }
        public required GeoJsonFeatureBaseBuilder.PropertyWritePlan Properties { get; init; }
        public required string ObjectIdFieldName { get; init; }
        public required OgcGeoJsonMemberWriter Members { get; init; }
    }

    private static bool CanUseDirectFeatureWrite(string outputFormat, OgcFeatureLinkTemplate? linkTemplate) =>
        linkTemplate is null &&
        (string.Equals(outputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(outputFormat, MediaTypes.Json, StringComparison.OrdinalIgnoreCase));

    private static GeoJsonFeature[] MaterializeDirectFallbackFeatures(
        ImmutableArray<Feature> items,
        DirectFeaturePayloadContext context)
    {
        var result = new GeoJsonFeature[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            result[i] = MaterializeDirectFallbackFeature(items[i], context);
        }

        return result;
    }

    private static GeoJsonFeature MaterializeDirectFallbackFeature(
        Feature feature,
        DirectFeaturePayloadContext context)
    {
        var featureLinks = context.LinkTemplate?.Build(
            OgcFeatureIdentifierResolver.FormatPublicId(feature, context.Resource));
        return ToOgcFeature(feature, new OgcFeatureProjection
        {
            Resource = context.Resource,
            AxisOrder = context.AxisOrder,
            GeometryServices = context.GeometryServices,
            ProjectedProperties = context.ProjectedProperties,
            Links = featureLinks,
            Schema = context.Schema,
            ExposedFields = context.ExposedFields
        });
    }

    internal static OgcCollectionPayload CreateDirectFeatureCollectionPayload(
        ImmutableArray<Feature> features,
        DirectFeaturePayloadContext context,
        HttpResponse response)
    {
        var plan = BuildDirectFeatureWritePlan(context);
        var estimatedCapacity = Math.Clamp(features.Length, 8, 256) * 512;
        PooledByteBuffer? buffer = new PooledByteBuffer(estimatedCapacity);
        try
        {
            int stableHashLength;
            using (var writer = new Utf8JsonWriter((IBufferWriter<byte>)buffer))
            {
                WriteCollectionHeader(writer);
                foreach (var feature in features)
                {
                    WriteDirectFeature(writer, feature, plan);
                }

                stableHashLength = WriteCollectionFooter(writer, new CollectionFooter(features.Length, context.Links, context.NumberMatched));
            }

            // Results.Bytes writes the page after this method and its caller have returned.
            var payload = new OgcCollectionPayload(buffer.WrittenMemory, stableHashLength);
            response.RegisterForDispose(buffer);
            buffer = null;
            return payload;
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    private static DirectFeatureWritePlan BuildDirectFeatureWritePlan(DirectFeaturePayloadContext context)
    {
        var schema = context.Schema ??
            new GeoJsonFeatureBaseBuilder.PreparedSchema(context.Resource, includeAdditionalAttributes: false);
        return new DirectFeatureWritePlan
        {
            IdFormat = context.IdFormat,
            Properties = OgcGeoJsonFeatureBuilder.PreparePropertyWritePlan(schema, context.ProjectedProperties),
            ObjectIdFieldName = OgcFeatureIdentifierResolver.ResolveObjectIdFieldName(context.Resource),
            Members = new OgcGeoJsonMemberWriter
            {
                AxisOrder = context.AxisOrder,
                GeometryServices = context.GeometryServices,
                GeometryType = OgcJsonContext.Default.SimpleGeoJsonGeometry,
                ValueType = OgcJsonContext.Default.Object
            }
        };
    }

    private static void WriteDirectFeature(
        Utf8JsonWriter writer,
        Feature feature,
        DirectFeatureWritePlan plan)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "Feature");
        var id = OgcFeatureIdentifierResolver.GetPublicIdForField(feature.Id, feature.Attributes, plan.ObjectIdFieldName);
        WriteDirectFeatureId(writer, id, plan.IdFormat);
        plan.Members.Write(writer, feature, plan.Properties);
        writer.WriteEndObject();
    }

    internal static void WriteDirectFeatureId(Utf8JsonWriter writer, object? id, FeatureIdFormat format)
    {
        if (format == FeatureIdFormat.StringOrInteger)
        {
            id = OgcExtensions.NormalizeFeatureId(id);
            if (id is null)
            {
                return;
            }
        }
        writer.WritePropertyName("id");
        WriteDirectValue(writer, id);
    }

    internal static void WriteDirectValue(Utf8JsonWriter writer, object? value)
        => OgcGeoJsonMemberWriter.WriteValue(writer, value, OgcJsonContext.Default.Object);
}
