// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal enum AttributeEncoding
{
    NamedMap,
    Positional,
}

internal static partial class GrpcConversionHelpers
{
    internal sealed class ProtoFeatureConversionOptions
    {
        public bool IncludeGeometry { get; init; } = true;
        public GeometryLimits? GeometryLimits { get; init; }
        public string? ObjectIdFieldName { get; init; }
        public IReadOnlySet<string>? HiddenFields { get; init; }
        public IReadOnlyDictionary<string, MetadataV2FieldType>? ExactFieldTypes { get; init; }
        public IReadOnlyDictionary<string, MetadataV2FieldType>? ReadFieldTypes { get; init; }
        public CoordinateEncoding CoordinateEncoding { get; init; } = CoordinateEncoding.PerVertex;
        public AttributeEncoding AttributeEncoding { get; init; } = AttributeEncoding.NamedMap;
        public IReadOnlyList<MetadataV2Field>? PositionalFields { get; init; }
    }

    internal static Proto.Feature ToProtoFeatureWithOptions(
        Feature feature,
        ProtoFeatureConversionOptions options)
    {
        var proto = new Proto.Feature { Id = feature.Id };

        if (options.AttributeEncoding == AttributeEncoding.Positional)
        {
            PopulatePositionalAttributes(proto, feature, options);
        }
        else
        {
            PopulateNamedAttributes(proto, feature, options);
        }

        if (options.IncludeGeometry && feature.Geometry is { Length: > 0 })
        {
            var geometry = ToProtoGeometry(feature.Geometry, options.GeometryLimits, options.CoordinateEncoding);
            if (geometry.ShapeCase != Proto.Geometry.ShapeOneofCase.None)
            {
                proto.Geometry = geometry;
            }
        }

        return proto;
    }

    private static void PopulateNamedAttributes(
        Proto.Feature proto,
        Feature feature,
        ProtoFeatureConversionOptions options)
    {
        foreach (var (key, value) in feature.Attributes)
        {
            if (FeatureAttributeVisibility.IsInternalAttribute(key) || options.HiddenFields?.Contains(key) == true)
            {
                continue;
            }

            if (options.ObjectIdFieldName is { Length: > 0 } && IsRepeatedObjectId(key, value, feature.Id, options.ObjectIdFieldName))
            {
                continue;
            }

            MetadataV2FieldType? fieldType = null;
            if (options.ExactFieldTypes is not null && options.ExactFieldTypes.TryGetValue(key, out var resolvedType))
            {
                fieldType = resolvedType;
            }
            else if (options.ReadFieldTypes is not null && options.ReadFieldTypes.TryGetValue(key, out var readType))
            {
                fieldType = readType;
            }
            proto.Attributes[key] = ToAttributeValue(value, fieldType);
        }
    }

    private static void PopulatePositionalAttributes(
        Proto.Feature proto,
        Feature feature,
        ProtoFeatureConversionOptions options)
    {
        var fields = options.PositionalFields;
        if (fields is not { Count: > 0 })
        {
            return;
        }

        proto.AttributeValues.Capacity = fields.Count;
        foreach (var field in fields)
        {
            proto.AttributeValues.Add(ResolvePositionalAttribute(feature, field, options));
        }
    }

    private static Proto.AttributeValue ResolvePositionalAttribute(
        Feature feature,
        MetadataV2Field field,
        ProtoFeatureConversionOptions options)
    {
        if (FeatureAttributeVisibility.IsInternalAttribute(field.Name) || options.HiddenFields?.Contains(field.Name) == true)
        {
            return new Proto.AttributeValue { NullValue = Proto.NullValue.NullValue };
        }

        if (TryGetAttributeValue(feature.Attributes, field.Name, out var rawValue))
        {
            return ToAttributeValue(rawValue, field.Type);
        }

        if (options.ObjectIdFieldName is { Length: > 0 }
            && string.Equals(field.Name, options.ObjectIdFieldName, StringComparison.OrdinalIgnoreCase))
        {
            return ToObjectIdAttributeValue(feature.Id, field.Type);
        }

        return new Proto.AttributeValue { NullValue = Proto.NullValue.NullValue };
    }

    private static Proto.AttributeValue ToObjectIdAttributeValue(long featureId, MetadataV2FieldType fieldType)
    {
        if (fieldType == MetadataV2FieldType.Integer && featureId is >= int.MinValue and <= int.MaxValue)
        {
            return new Proto.AttributeValue { Int32Value = (int)featureId };
        }

        return new Proto.AttributeValue { Int64Value = featureId };
    }

    private static Proto.AttributeValue? ToDateTimeAttributeValue(object value)
    {
        if (value is DateTime dt)
        {
            return new Proto.AttributeValue { DatetimeValue = ToUnixMilliseconds(dt) };
        }

        if (value is DateTimeOffset dto)
        {
            return new Proto.AttributeValue { DatetimeValue = dto.ToUnixTimeMilliseconds() };
        }

        var text = ExtractJsonOrString(value);
        if (text is null)
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
                ? new Proto.AttributeValue { DatetimeValue = parsed.ToUnixTimeMilliseconds() }
                : null;
    }

    private static Proto.AttributeValue? ToBinaryAttributeValue(object value)
    {
        if (value is byte[] rawBytes)
        {
            return new Proto.AttributeValue { BytesValue = ByteString.CopyFrom(rawBytes) };
        }

        if (value is ReadOnlyMemory<byte> memory)
        {
            return new Proto.AttributeValue { BytesValue = ByteString.CopyFrom(memory.Span) };
        }

        var text = ExtractJsonOrString(value);
        if (text is null)
        {
            return null;
        }

        try
        {
            return new Proto.AttributeValue { BytesValue = ByteString.CopyFrom(Convert.FromBase64String(text)) };
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? ExtractJsonOrString(object value) => value switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
        _ => null
    };
}
