// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FlatGeobuf;
using FlatGeobuf.NTS;
using Google.FlatBuffers;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using FlatGeobufFeature = FlatGeobuf.Feature;
using NtsFeature = NetTopologySuite.Features.Feature;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

// Reads features in file order, decoding every FlatGeobuf column type. The library decodes the geometry, but its
// own property decoding rejects Json and Binary columns, which Honua's FlatGeobuf export writes.
internal static class FlatGeobufFeatureDecoder
{
    private readonly record struct DecodingContext(
        GeometryFactory Factory,
        FlatGeobufCoordinateSequenceFactory SequenceFactory,
        HeaderT Header)
    {
        public required List<ColumnT> Columns { get; init; }
    }

    internal static IEnumerable<IFeature> ReadFeatures(Stream stream, long featuresStart)
    {
        var header = Helpers.ReadHeader(stream).UnPack();
        stream.Position = featuresStart;

        var sequenceFactory = new FlatGeobufCoordinateSequenceFactory();
        var decoding = new DecodingContext(
            new GeometryFactory(sequenceFactory),
            sequenceFactory,
            header)
        {
            Columns = header.Columns ?? []
        };
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var featureIndex = 0;
        while (stream.Position < stream.Length)
        {
            var feature = FlatGeobufFeature.GetRootAsFeature(new ByteBuffer(ReadLengthPrefixed(reader)));
            yield return DecodeFeature(feature, featureIndex++, decoding);
        }
    }

    private static IFeature DecodeFeature(FlatGeobufFeature feature, int featureIndex, DecodingContext decoding)
    {
        NtsGeometry? geometry;
        try
        {
            geometry = ReadGeometry(feature, decoding);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return new UnreadableSourceFeature(featureIndex, "the FlatGeobuf geometry is invalid and could not be converted");
        }

        return new NtsFeature(geometry, ReadProperties(feature, decoding.Columns));
    }

    private static NtsGeometry? ReadGeometry(FlatGeobufFeature feature, DecodingContext decoding)
        => feature.Geometry is { } geometry
            ? GeometryConversions.FromFlatbuf(decoding.Factory, decoding.SequenceFactory, ref geometry, decoding.Header)
            : null;

    private static AttributesTable? ReadProperties(FlatGeobufFeature feature, List<ColumnT> columns)
    {
        if (feature.PropertiesLength == 0)
        {
            return null;
        }

        using var properties = new MemoryStream(feature.GetPropertiesArray(), writable: false);
        using var reader = new BinaryReader(properties, Encoding.UTF8);
        var attributes = new AttributesTable();
        while (properties.Position < properties.Length)
        {
            var column = columns[reader.ReadUInt16()];
            attributes.Add(column.Name, ReadValue(reader, column.Type));
        }

        return attributes;
    }

    private static object ReadValue(BinaryReader reader, ColumnType type) => type switch
    {
        ColumnType.Bool => reader.ReadBoolean(),
        ColumnType.UByte => reader.ReadByte(),
        ColumnType.Byte => reader.ReadSByte(),
        ColumnType.Short => reader.ReadInt16(),
        ColumnType.UShort => reader.ReadUInt16(),
        ColumnType.Int => reader.ReadInt32(),
        ColumnType.UInt => reader.ReadUInt32(),
        ColumnType.Long => reader.ReadInt64(),
        ColumnType.ULong => reader.ReadUInt64(),
        ColumnType.Float => reader.ReadSingle(),
        ColumnType.Double => reader.ReadDouble(),
        ColumnType.String or ColumnType.DateTime => Encoding.UTF8.GetString(ReadLengthPrefixed(reader)),
        ColumnType.Json => ReadJson(ReadLengthPrefixed(reader)),
        ColumnType.Binary => ReadLengthPrefixed(reader),
        _ => throw new InvalidDataException($"The FlatGeobuf column type {type} is not supported.")
    };

    private static byte[] ReadLengthPrefixed(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        var remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        return length >= 0 && length <= remaining ? reader.ReadBytes(length) : throw new EndOfStreamException();
    }

    // Json values keep their structure, as GeoJSON nested properties do; text that is not JSON stays text.
    private static object ReadJson(byte[] utf8)
    {
        try
        {
            return JsonElement.Parse(utf8);
        }
        catch (JsonException)
        {
            return Encoding.UTF8.GetString(utf8);
        }
    }
}
