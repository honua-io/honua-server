// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Grpc.Core;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Protocols.Grpc;

// Lossless geospatial-grpc 1.2 attribute values: calendar dates, local times, offset
// timestamps and exact decimals. Lexically invalid input throws ArgumentException, which
// the edit path reports as INVALID_ARGUMENT before any write.
internal static class GrpcTypedValues
{
    private const string DateFormat = "yyyy'-'MM'-'dd";

    public static DateOnly ParseDate(string value) => ExactAttributeValues.ParseDate(value);
    public static TimeOnly ParseTime(string value) => ExactAttributeValues.ParseTime(value);
    public static DateTimeOffset ParseTimestampOffset(string value)
        => PreserveRangeFailure(() => ExactAttributeValues.ParseTimestampOffset(value));
    public static decimal ParseDecimal(string value)
        => PreserveRangeFailure(() => ExactAttributeValues.ParseDecimal(value));

    public static string EpochRangeMessage(string subject)
        => string.Create(CultureInfo.InvariantCulture,
            $"{subject} must be epoch milliseconds between {ExactAttributeValues.MinEpochMilliseconds} and {ExactAttributeValues.MaxUtcEpochMilliseconds}.");

    private static T PreserveRangeFailure<T>(Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (ExactValueRangeException exception)
        {
            throw new UnstorableValueException(exception.Message);
        }
    }

    // Legacy field types keep their existing wire representation.
    public static string ToInvariantText(object value) => value switch
    {
        DateOnly date => FormatDate(date),
        TimeOnly time => FormatTime(time),
        Guid guid => guid.ToString("D"),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    public static string FormatDate(DateOnly date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

    public static string FormatTime(TimeOnly time) => ExactAttributeValues.FormatTime(time);

    public static GrpcExactValue ExactDecimal(string value)
    {
        _ = ParseDecimal(value);
        return new(MetadataV2FieldType.Decimal, value);
    }

    public static GrpcExactValue ExactTimestampOffset(string value)
    {
        _ = ParseTimestampOffset(value);
        return new(MetadataV2FieldType.TimestampOffset, value);
    }

    // Field types whose values travel in their own wire case rather than as plain scalars.
    public static bool IsExactWireType(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Decimal or MetadataV2FieldType.TimestampOffset or MetadataV2FieldType.Json;

    public static IReadOnlyDictionary<string, MetadataV2FieldType>? BuildExactFieldTypeMap(
        IReadOnlyList<MetadataV2Field>? fields)
        => BuildFieldTypeMap(fields, IsExactWireType);

    // Includes DateTime and Binary so read-time encoding emits datetime_value / bytes_value even when
    // stored attributes arrive as ISO-8601 or base64 text, without altering edit-time strictness.
    public static IReadOnlyDictionary<string, MetadataV2FieldType>? BuildReadFieldTypeMap(
        IReadOnlyList<MetadataV2Field>? fields)
        => BuildFieldTypeMap(fields, static type => IsExactWireType(type) || type is MetadataV2FieldType.DateTime or MetadataV2FieldType.Binary);

    private static Dictionary<string, MetadataV2FieldType>? BuildFieldTypeMap(
        IReadOnlyList<MetadataV2Field>? fields,
        Func<MetadataV2FieldType, bool> predicate)
    {
        if (fields is null || fields.Count == 0)
        {
            return null;
        }

        Dictionary<string, MetadataV2FieldType>? map = null;
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (predicate(field.Type))
            {
                map ??= new Dictionary<string, MetadataV2FieldType>(StringComparer.OrdinalIgnoreCase);
                map.TryAdd(field.Name, field.Type);
            }
        }

        return map;
    }

    // Exact values use JSON strings in canonical storage; schema types supply their meaning.
    // The wire discriminator must agree with the declared type before entering the writer.
    public static FeatureEditBatch EnsureStorable(MetadataV2Object resource, FeatureEditBatch batch)
    {
        var exactFieldTypes = BuildExactFieldTypeMap(resource.SchemaFields);
        return batch with
        {
            Creates = NormalizeFeatures(exactFieldTypes, batch.Creates),
            Updates = NormalizeFeatures(exactFieldTypes, batch.Updates),
            Operations = batch.Operations.IsDefault ? [] : batch.Operations.Select(operation => operation with
            {
                Feature = operation.Feature is { } feature ? NormalizeFeature(exactFieldTypes, feature) : null
            }).ToImmutableArray()
        };
    }

    private static ImmutableArray<Feature> NormalizeFeatures(
        IReadOnlyDictionary<string, MetadataV2FieldType>? exactFieldTypes,
        ImmutableArray<Feature> features)
        => features.IsDefault ? [] : features.Select(feature => NormalizeFeature(exactFieldTypes, feature)).ToImmutableArray();

    private static Feature NormalizeFeature(
        IReadOnlyDictionary<string, MetadataV2FieldType>? exactFieldTypes,
        Feature feature)
    {
        ImmutableDictionary<string, object?>.Builder? attributes = null;
        foreach (var (name, value) in feature.Attributes)
        {
            MetadataV2FieldType? exactType = exactFieldTypes is not null && exactFieldTypes.TryGetValue(name, out var resolved)
                ? resolved
                : null;
            if (value is GrpcExactValue exact)
            {
                if (exactType != exact.Type)
                {
                    throw CannotPreserve(name);
                }
                attributes ??= feature.Attributes.ToBuilder();
                attributes[name] = exact.Type == MetadataV2FieldType.Json ? ParseJson(exact.Text) : exact.Text;
            }
            else if (value is decimal or DateTimeOffset)
            {
                throw CannotPreserve(name);
            }
            else if (value is not null && exactType is { } type && type != MetadataV2FieldType.Json)
            {
                // Plain strings, numbers and legacy datetime values cannot substitute for an exact wire case.
                // A JSON field still accepts a legacy string_value as a JSON string.
                throw CannotPreserve(name);
            }
        }

        return attributes is null ? feature : feature with { Attributes = attributes.ToImmutable() };
    }

    private static object ParseJson(string text)
    {
        try
        {
            return JsonElement.Parse(text);
        }
        catch (JsonException)
        {
            return new InvalidJsonText();
        }
    }

    private static RpcException CannotPreserve(string name)
        => new(new Status(StatusCode.FailedPrecondition, $"Field '{name}' requires a matching exact value and storage type."));
}

// A lexically valid value the server cannot hold without loss: FAILED_PRECONDITION, not INVALID_ARGUMENT.
internal sealed class UnstorableValueException(string message) : Exception(message);

internal readonly record struct GrpcExactValue(MetadataV2FieldType Type, string Text);

// json_value text that is not exactly one JSON value, carried to row validation so only its row fails.
internal sealed record InvalidJsonText;
