// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using FluentAssertions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// Minimal strict decoder for the GeoServices FeatureCollectionPBuffer wire format emitted by PbfQueryFormatter.
internal static class FeatureCollectionPBufferAssertions
{
    internal sealed record DecodedCollection(string Version, DecodedQueryResult QueryResult);

    internal sealed record DecodedQueryResult(
        DecodedFeatureResult? FeatureResult,
        DecodedExtentCountResult? ExtentCountResult);

    internal sealed class DecodedFeatureResult
    {
        public string ObjectIdFieldName { get; init; } = string.Empty;
        public int? Wkid { get; init; }
        public int? LatestWkid { get; init; }
        public int FieldCount { get; init; }
        public int FeatureCount { get; init; }
        public IReadOnlyList<long?> ObjectIds { get; init; } = [];
    }

    internal sealed class DecodedExtentCountResult
    {
        public int? ExtentWkid { get; init; }
        public ulong? Count { get; init; }
    }

    private readonly struct DecodedField
    {
        public int FieldNumber { get; init; }
        public int WireType { get; init; }
        public ulong Varint { get; init; }
        public int Start { get; init; }
        public int Length { get; init; }
        public int NextOffset { get; init; }
    }

    private delegate void FieldVisitor(DecodedField field, ReadOnlySpan<byte> bytesValue);

    public static DecodedCollection Decode(byte[] payload)
    {
        payload.Should().NotBeEmpty("a GeoServices PBF response must contain encoded protobuf bytes");

        string? version = null;
        DecodedQueryResult? queryResult = null;

        ForEachField(payload, (field, bytes) =>
        {
            switch (field.FieldNumber)
            {
                case 1:
                    field.WireType.Should().Be(2, "FeatureCollectionPBuffer.version must be length-delimited");
                    version = Encoding.UTF8.GetString(bytes);
                    break;
                case 2:
                    field.WireType.Should().Be(2, "FeatureCollectionPBuffer.queryResult must be length-delimited");
                    queryResult = DecodeQueryResult(bytes);
                    break;
            }
        });

        version.Should().Be("1.0", "FeatureCollectionPBuffer.version must match the GeoServices PBF version");
        queryResult.Should().NotBeNull("FeatureCollectionPBuffer must include a queryResult message");
        return new DecodedCollection(version!, queryResult!);
    }

    private static DecodedQueryResult DecodeQueryResult(ReadOnlySpan<byte> payload)
    {
        DecodedFeatureResult? featureResult = null;
        DecodedExtentCountResult? extentCountResult = null;

        ForEachField(payload, (field, bytes) =>
        {
            switch (field.FieldNumber)
            {
                case 1:
                    field.WireType.Should().Be(2, "QueryResult.featureResult must be length-delimited");
                    featureResult = DecodeFeatureResult(bytes);
                    break;
                case 4:
                    field.WireType.Should().Be(2, "QueryResult.extentCountResult must be length-delimited");
                    extentCountResult = DecodeExtentCountResult(bytes);
                    break;
            }
        });

        return new DecodedQueryResult(featureResult, extentCountResult);
    }

    private static DecodedFeatureResult DecodeFeatureResult(ReadOnlySpan<byte> payload)
    {
        var objectIdFieldName = string.Empty;
        (int? Wkid, int? LatestWkid) spatialReference = default;
        var fieldNames = new List<string>();
        var integerAttributes = new List<Dictionary<int, long>>();

        ForEachField(payload, (field, bytes) =>
        {
            switch (field.FieldNumber)
            {
                case 1:
                    field.WireType.Should().Be(2, "FeatureResult.objectIdFieldName must be length-delimited");
                    objectIdFieldName = Encoding.UTF8.GetString(bytes);
                    break;
                case 8:
                    field.WireType.Should().Be(2, "FeatureResult.spatialReference must be length-delimited");
                    spatialReference = DecodeSpatialReference(bytes);
                    break;
                case 13:
                    field.WireType.Should().Be(2, "FeatureResult.fields entry must be length-delimited");
                    fieldNames.Add(DecodeFieldName(bytes));
                    break;
                case 15:
                    field.WireType.Should().Be(2, "FeatureResult.features entry must be length-delimited");
                    integerAttributes.Add(DecodeIntegerAttributes(bytes));
                    break;
            }
        });

        return new DecodedFeatureResult
        {
            ObjectIdFieldName = objectIdFieldName,
            Wkid = spatialReference.Wkid,
            LatestWkid = spatialReference.LatestWkid,
            FieldCount = fieldNames.Count,
            FeatureCount = integerAttributes.Count,
            ObjectIds = SelectValues(integerAttributes, fieldNames.IndexOf(objectIdFieldName))
        };
    }

    private static long?[] SelectValues(List<Dictionary<int, long>> integerAttributes, int fieldIndex)
        => [.. integerAttributes.Select(values => values.TryGetValue(fieldIndex, out var value) ? value : (long?)null)];

    private static string DecodeFieldName(ReadOnlySpan<byte> payload)
    {
        var name = string.Empty;
        ForEachField(payload, (field, bytes) =>
        {
            if (field.FieldNumber == 1)
            {
                name = Encoding.UTF8.GetString(bytes);
            }
        });
        return name;
    }

    private static Dictionary<int, long> DecodeIntegerAttributes(ReadOnlySpan<byte> payload)
    {
        var valuesByFieldIndex = new Dictionary<int, long>();
        ForEachField(payload, (field, bytes) =>
        {
            if (field.FieldNumber == 1 && DecodeIntegerValue(bytes) is var (fieldIndex, value) && value is { } integer)
            {
                valuesByFieldIndex[fieldIndex] = integer;
            }
        });
        return valuesByFieldIndex;
    }

    private static (int FieldIndex, long? Value) DecodeIntegerValue(ReadOnlySpan<byte> payload)
    {
        var fieldIndex = -1;
        long? value = null;
        ForEachField(payload, (field, _) =>
        {
            switch (field.FieldNumber)
            {
                case 4:
                    value = (long)(field.Varint >> 1) ^ -(long)(field.Varint & 1);
                    break;
                case 5 or 6 or 7:
                    value = unchecked((long)field.Varint);
                    break;
                case 11:
                    fieldIndex = checked((int)field.Varint);
                    break;
            }
        });
        return (fieldIndex, value);
    }

    private static DecodedExtentCountResult DecodeExtentCountResult(ReadOnlySpan<byte> payload)
    {
        int? wkid = null;
        ulong? count = null;

        ForEachField(payload, (field, bytes) =>
        {
            switch (field.FieldNumber)
            {
                case 1:
                    field.WireType.Should().Be(2, "ExtentCountResult.extent must be length-delimited");
                    wkid = DecodeEnvelopeWkid(bytes);
                    break;
                case 2:
                    field.WireType.Should().Be(0, "ExtentCountResult.count must be a varint");
                    count = field.Varint;
                    break;
            }
        });

        return new DecodedExtentCountResult { ExtentWkid = wkid, Count = count };
    }

    private static int? DecodeEnvelopeWkid(ReadOnlySpan<byte> payload)
    {
        int? wkid = null;
        ForEachField(payload, (field, bytes) =>
        {
            if (field.FieldNumber is >= 1 and <= 4)
            {
                field.WireType.Should().Be(1, "Envelope bounds must be 64-bit doubles");
                var bound = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
                double.IsFinite(bound).Should().BeTrue("Envelope bounds must be finite doubles");
            }
            else if (field.FieldNumber == 5)
            {
                field.WireType.Should().Be(2, "Envelope.spatialReference must be length-delimited");
                (wkid, var _) = DecodeSpatialReference(bytes);
            }
        });
        return wkid;
    }

    private static (int? Wkid, int? LatestWkid) DecodeSpatialReference(ReadOnlySpan<byte> payload)
    {
        int? wkid = null;
        int? latestWkid = null;
        ForEachField(payload, (field, _) =>
        {
            switch (field.FieldNumber)
            {
                case 1:
                    field.WireType.Should().Be(0, "SpatialReference.wkid must be a varint");
                    wkid = checked((int)field.Varint);
                    break;
                case 2:
                    field.WireType.Should().Be(0, "SpatialReference.latestWkid must be a varint");
                    latestWkid = checked((int)field.Varint);
                    break;
            }
        });
        return (wkid, latestWkid);
    }

    private static void ForEachField(ReadOnlySpan<byte> payload, FieldVisitor visitor)
    {
        var offset = 0;
        while (offset < payload.Length)
        {
            var (tag, nextOffset) = ReadVarint(payload, offset);
            var fieldNumber = checked((int)(tag >> 3));
            fieldNumber.Should().BeGreaterThan(0, "protobuf field numbers must be positive");
            var wireType = (int)(tag & 0x07);
            var field = ReadFieldValue(payload, nextOffset, wireType);
            var tagged = new DecodedField
            {
                FieldNumber = fieldNumber,
                WireType = wireType,
                Varint = field.Varint,
                Start = field.Start,
                Length = field.Length,
                NextOffset = field.NextOffset
            };
            visitor(tagged, payload.Slice(tagged.Start, tagged.Length));
            offset = tagged.NextOffset;
        }
    }

    private static DecodedField ReadFieldValue(ReadOnlySpan<byte> payload, int offset, int wireType)
    {
        switch (wireType)
        {
            case 0:
                var (value, next) = ReadVarint(payload, offset);
                return new DecodedField { Varint = value, NextOffset = next };
            case 1:
                return ReadFixedField(payload, offset, 8);
            case 2:
                var (lengthValue, start) = ReadVarint(payload, offset);
                var length = checked((int)lengthValue);
                (length >= 0 && length <= payload.Length - start).Should().BeTrue("truncated length-delimited protobuf field");
                return new DecodedField { Start = start, Length = length, NextOffset = start + length };
            case 5:
                return ReadFixedField(payload, offset, 4);
            default:
                throw new InvalidOperationException($"Unsupported protobuf wire type {wireType}.");
        }
    }

    private static DecodedField ReadFixedField(ReadOnlySpan<byte> payload, int offset, int width)
    {
        (offset <= payload.Length - width).Should().BeTrue($"truncated {width * 8}-bit protobuf field");
        return new DecodedField { Start = offset, Length = width, NextOffset = offset + width };
    }

    private static (ulong Value, int NextOffset) ReadVarint(ReadOnlySpan<byte> data, int offset)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            (offset < data.Length).Should().BeTrue("unexpected end of protobuf varint");
            var b = data[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return (value, offset);
            }

            shift += 7;
            (shift < 64).Should().BeTrue("protobuf varint overflow");
        }
    }
}
