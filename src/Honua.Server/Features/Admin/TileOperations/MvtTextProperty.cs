// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Google.Protobuf;

namespace Honua.Server.Features.Admin.TileOperations;

// Rewrites one feature property of a Mapbox Vector Tile so every value it carries is text. An Export
// whose identity is the object id renders it as text; its tiles must carry the same text value.
internal static class MvtTextProperty
{
    private const int TileLayers = 3;
    private const int LayerFeatures = 2;
    private const int LayerKeys = 3;
    private const int LayerValues = 4;
    private const int FeatureTags = 2;
    private const int ValueString = 1;
    private const int ValueFloat = 2;
    private const int ValueDouble = 3;
    private const int ValueInt = 4;
    private const int ValueUInt = 5;
    private const int ValueSInt = 6;
    private const int ValueBool = 7;

    public static byte[] Rewrite(byte[] tile, string propertyName)
    {
        using var output = new MemoryStream(tile.Length + 64);
        using var writer = new CodedOutputStream(output, leaveOpen: true);
        using var reader = new CodedInputStream(tile);
        uint tag;
        while ((tag = reader.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) == TileLayers && WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
            {
                writer.WriteTag(tag);
                writer.WriteBytes(ByteString.CopyFrom(RewriteLayer(reader.ReadBytes().ToByteArray(), propertyName)));
            }
            else
            {
                CopyField(reader, writer, tag);
            }
        }

        writer.Flush();
        return output.ToArray();
    }

    private readonly record struct ValueTable(List<ByteString> Values, Dictionary<int, int> TextValueIndex);

    private readonly record struct LayerParts(List<string> Keys, List<ByteString> Values, List<ByteString> Features);

    private static byte[] RewriteLayer(byte[] layer, string propertyName)
    {
        using var others = new MemoryStream();
        var parts = ReadLayerParts(layer, others);
        var keyIndex = parts.Keys.FindIndex(key => string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase));
        if (keyIndex < 0)
        {
            return layer;
        }

        var table = new ValueTable(parts.Values, new Dictionary<int, int>());
        var rewrittenFeatures = parts.Features.Select(feature => RewriteFeature(feature, (uint)keyIndex, table)).ToList();
        return WriteRewrittenLayer(others, rewrittenFeatures, parts.Values);
    }

    private static LayerParts ReadLayerParts(byte[] layer, MemoryStream others)
    {
        var keys = new List<string>();
        var values = new List<ByteString>();
        var features = new List<ByteString>();
        using var otherWriter = new CodedOutputStream(others, leaveOpen: true);
        using var reader = new CodedInputStream(layer);
        uint tag;
        while ((tag = reader.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case LayerFeatures:
                    features.Add(reader.ReadBytes());
                    break;
                case LayerKeys:
                    var key = reader.ReadString();
                    keys.Add(key);
                    otherWriter.WriteTag(tag);
                    otherWriter.WriteString(key);
                    break;
                case LayerValues:
                    values.Add(reader.ReadBytes());
                    break;
                default:
                    CopyField(reader, otherWriter, tag);
                    break;
            }
        }

        otherWriter.Flush();
        return new LayerParts(keys, values, features);
    }

    private static byte[] WriteRewrittenLayer(MemoryStream others, List<ByteString> features, List<ByteString> values)
    {
        using var output = new MemoryStream((int)others.Length + 64);
        others.Position = 0;
        others.CopyTo(output);
        using var writer = new CodedOutputStream(output, leaveOpen: true);
        foreach (var feature in features)
        {
            writer.WriteTag(LayerFeatures, WireFormat.WireType.LengthDelimited);
            writer.WriteBytes(feature);
        }

        foreach (var value in values)
        {
            writer.WriteTag(LayerValues, WireFormat.WireType.LengthDelimited);
            writer.WriteBytes(value);
        }

        writer.Flush();
        return output.ToArray();
    }

    // Repeated tags may arrive packed, unpacked or split across segments; they are read as one
    // sequence of key/value pairs and written back as a single packed field.
    private static ByteString RewriteFeature(ByteString feature, uint keyIndex, ValueTable table)
    {
        using var output = new MemoryStream(feature.Length + 8);
        using var writer = new CodedOutputStream(output, leaveOpen: true);
        using var reader = new CodedInputStream(feature.ToByteArray());
        var tags = new List<uint>();
        uint tag;
        while ((tag = reader.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != FeatureTags)
            {
                CopyField(reader, writer, tag);
            }
            else if (WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
            {
                tags.AddRange(ReadPacked(reader.ReadBytes()));
            }
            else
            {
                tags.Add(reader.ReadUInt32());
            }
        }

        for (var i = 0; i + 1 < tags.Count; i += 2)
        {
            if (tags[i] == keyIndex)
            {
                tags[i + 1] = (uint)TextValueIndex((int)tags[i + 1], table.Values, table.TextValueIndex);
            }
        }

        if (tags.Count > 0)
        {
            writer.WriteTag(FeatureTags, WireFormat.WireType.LengthDelimited);
            writer.WriteBytes(WritePacked(tags));
        }

        writer.Flush();
        return ByteString.CopyFrom(output.ToArray());
    }

    private static int TextValueIndex(int valueIndex, List<ByteString> values, Dictionary<int, int> textValueIndex)
    {
        if (textValueIndex.TryGetValue(valueIndex, out var existing))
        {
            return existing;
        }

        if (valueIndex < 0 || valueIndex >= values.Count)
        {
            throw new InvalidDataException("Vector tile feature references a value the layer does not hold.");
        }

        var text = ReadValueAsText(values[valueIndex]);
        var index = valueIndex;
        if (text is not null)
        {
            using var encoded = new MemoryStream();
            using var writer = new CodedOutputStream(encoded, leaveOpen: true);
            writer.WriteTag(ValueString, WireFormat.WireType.LengthDelimited);
            writer.WriteString(text);
            writer.Flush();
            values.Add(ByteString.CopyFrom(encoded.ToArray()));
            index = values.Count - 1;
        }

        textValueIndex[valueIndex] = index;
        return index;
    }

    // Null when the value is already text.
    private static string? ReadValueAsText(ByteString value)
    {
        using var reader = new CodedInputStream(value.ToByteArray());
        var tag = reader.ReadTag();
        return WireFormat.GetTagFieldNumber(tag) switch
        {
            ValueString => null,
            ValueFloat => reader.ReadFloat().ToString("R", CultureInfo.InvariantCulture),
            ValueDouble => reader.ReadDouble().ToString("R", CultureInfo.InvariantCulture),
            ValueInt => reader.ReadInt64().ToString(CultureInfo.InvariantCulture),
            ValueUInt => reader.ReadUInt64().ToString(CultureInfo.InvariantCulture),
            ValueSInt => reader.ReadSInt64().ToString(CultureInfo.InvariantCulture),
            ValueBool => reader.ReadBool() ? "true" : "false",
            _ => throw new InvalidDataException("Vector tile value has no supported type.")
        };
    }

    private static List<uint> ReadPacked(ByteString packed)
    {
        var result = new List<uint>();
        using var reader = new CodedInputStream(packed.ToByteArray());
        while (!reader.IsAtEnd)
        {
            result.Add(reader.ReadUInt32());
        }

        return result;
    }

    private static ByteString WritePacked(List<uint> values)
    {
        using var output = new MemoryStream();
        using var writer = new CodedOutputStream(output, leaveOpen: true);
        foreach (var value in values)
        {
            writer.WriteUInt32(value);
        }

        writer.Flush();
        return ByteString.CopyFrom(output.ToArray());
    }

    private static void CopyField(CodedInputStream reader, CodedOutputStream writer, uint tag)
    {
        writer.WriteTag(tag);
        switch (WireFormat.GetTagWireType(tag))
        {
            case WireFormat.WireType.Varint:
                writer.WriteUInt64(reader.ReadUInt64());
                break;
            case WireFormat.WireType.Fixed64:
                writer.WriteFixed64(reader.ReadFixed64());
                break;
            case WireFormat.WireType.Fixed32:
                writer.WriteFixed32(reader.ReadFixed32());
                break;
            case WireFormat.WireType.LengthDelimited:
                writer.WriteBytes(reader.ReadBytes());
                break;
            default:
                throw new InvalidDataException("Vector tile holds a field with an unsupported wire type.");
        }
    }
}
