// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Google.Protobuf;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class PMTilesExportTextIdentityTests
{
    [UnitTest]
    public void Rewrite_IntegerObjectId_BecomesTextAndOtherPropertiesKeepTheirValues()
    {
        var tile = Tile(
            keys: ["objectid", "lanes"],
            values: [IntValue(123), IntValue(4), IntValue(124)],
            features: [[0, 0, 1, 1], [0, 2, 1, 1]]);

        var layer = DecodeLayer(MvtTextProperty.Rewrite(tile, "objectid"));

        layer.PropertyOf(0, "objectid").Should().Be("text:123");
        layer.PropertyOf(1, "objectid").Should().Be("text:124");
        layer.PropertyOf(0, "lanes").Should().Be("int:4");
        layer.Name.Should().Be("layer");
    }

    [UnitTest]
    public void Rewrite_LayerWithoutTheProperty_IsUnchanged()
    {
        var tile = Tile(keys: ["lanes"], values: [IntValue(4)], features: [[0, 0]]);

        MvtTextProperty.Rewrite(tile, "objectid").Should().Equal(tile);
    }

    private static byte[] Tile(string[] keys, ByteString[] values, uint[][] features)
    {
        var layer = Message(writer =>
        {
            writer.WriteTag(1, WireFormat.WireType.LengthDelimited);
            writer.WriteString("layer");
            foreach (var tags in features)
            {
                writer.WriteTag(2, WireFormat.WireType.LengthDelimited);
                writer.WriteBytes(Message(feature =>
                {
                    feature.WriteTag(2, WireFormat.WireType.LengthDelimited);
                    feature.WriteBytes(Message(packed =>
                    {
                        foreach (var tag in tags)
                        {
                            packed.WriteUInt32(tag);
                        }
                    }));
                }));
            }

            foreach (var key in keys)
            {
                writer.WriteTag(3, WireFormat.WireType.LengthDelimited);
                writer.WriteString(key);
            }

            foreach (var value in values)
            {
                writer.WriteTag(4, WireFormat.WireType.LengthDelimited);
                writer.WriteBytes(value);
            }

            writer.WriteTag(5, WireFormat.WireType.Varint);
            writer.WriteUInt32(4096);
        });
        return Message(writer =>
        {
            writer.WriteTag(3, WireFormat.WireType.LengthDelimited);
            writer.WriteBytes(layer);
        }).ToByteArray();
    }

    private static ByteString IntValue(long value) => Message(writer =>
    {
        writer.WriteTag(4, WireFormat.WireType.Varint);
        writer.WriteInt64(value);
    });

    private static ByteString Message(Action<CodedOutputStream> write)
    {
        using var output = new MemoryStream();
        using (var writer = new CodedOutputStream(output, leaveOpen: true))
        {
            write(writer);
        }

        return ByteString.CopyFrom(output.ToArray());
    }

    private static DecodedLayer DecodeLayer(byte[] tile)
    {
        using var tileReader = new CodedInputStream(tile);
        tileReader.ReadTag();
        var decoded = new DecodedLayer();
        using var reader = new CodedInputStream(tileReader.ReadBytes().ToByteArray());
        uint tag;
        while ((tag = reader.ReadTag()) != 0)
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1:
                    decoded.Name = reader.ReadString();
                    break;
                case 2:
                    using (var feature = new CodedInputStream(reader.ReadBytes().ToByteArray()))
                    {
                        feature.ReadTag();
                        using var packed = new CodedInputStream(feature.ReadBytes().ToByteArray());
                        var tags = new List<uint>();
                        while (!packed.IsAtEnd)
                        {
                            tags.Add(packed.ReadUInt32());
                        }

                        decoded.Features.Add(tags);
                    }

                    break;
                case 3:
                    decoded.Keys.Add(reader.ReadString());
                    break;
                case 4:
                    using (var value = new CodedInputStream(reader.ReadBytes().ToByteArray()))
                    {
                        decoded.Values.Add(WireFormat.GetTagFieldNumber(value.ReadTag()) switch
                        {
                            1 => "text:" + value.ReadString(),
                            4 => "int:" + value.ReadInt64().ToString(System.Globalization.CultureInfo.InvariantCulture),
                            _ => "other"
                        });
                    }

                    break;
                default:
                    reader.SkipLastField();
                    break;
            }
        }

        return decoded;
    }

    private sealed class DecodedLayer
    {
        public string Name { get; set; } = string.Empty;

        public List<List<uint>> Features { get; } = [];

        public List<string> Keys { get; } = [];

        public List<string> Values { get; } = [];

        public string? PropertyOf(int feature, string key)
        {
            var keyIndex = Keys.IndexOf(key);
            var tags = Features[feature];
            for (var i = 0; i + 1 < tags.Count; i += 2)
            {
                if (tags[i] == keyIndex)
                {
                    return Values[(int)tags[i + 1]];
                }
            }

            return null;
        }
    }
}
