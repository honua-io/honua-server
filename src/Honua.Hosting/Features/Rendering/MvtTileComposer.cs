// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Rendering;

// Packs single-layer Mapbox Vector Tiles into one tile. A tile's layers are a repeated protobuf field, so the
// layers of several encoded tiles concatenate into one valid tile once each is renamed to a distinct name.
internal static class MvtTileComposer
{
    private const int TileLayersField = 3;
    private const int LayerNameField = 1;
    private const int VarintWireType = 0;
    private const int Fixed64WireType = 1;
    private const int LengthDelimitedWireType = 2;
    private const int Fixed32WireType = 5;

    internal static byte[] Compose(IReadOnlyList<NamedMvtTile> tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        using var output = new MemoryStream();
        foreach (var tile in tiles)
        {
            var reader = new ProtobufReader(tile.Tile);
            while (!reader.AtEnd)
            {
                var (field, wireType) = reader.ReadKey();
                if (wireType != LengthDelimitedWireType || field != TileLayersField)
                {
                    reader.SkipField(wireType);
                    continue;
                }

                var layer = reader.ReadLengthDelimited();
                WriteLengthDelimited(output, TileLayersField, RenameLayer(layer, tile.LayerName));
            }
        }

        return output.ToArray();
    }

    private static byte[] RenameLayer(ReadOnlySpan<byte> layer, string name)
    {
        using var output = new MemoryStream(layer.Length + name.Length + 8);
        WriteLengthDelimited(output, LayerNameField, System.Text.Encoding.UTF8.GetBytes(name));
        var reader = new ProtobufReader(layer);
        while (!reader.AtEnd)
        {
            var start = reader.Position;
            var (field, wireType) = reader.ReadKey();
            reader.SkipField(wireType);
            if (field != LayerNameField)
            {
                output.Write(layer[start..reader.Position]);
            }
        }

        return output.ToArray();
    }

    private ref struct ProtobufReader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;

        internal int Position { get; private set; }

        internal readonly bool AtEnd => Position >= _bytes.Length;

        internal (int Field, int WireType) ReadKey()
        {
            var key = ReadVarint();
            return ((int)(key >> 3), (int)(key & 0x7));
        }

        internal ReadOnlySpan<byte> ReadLengthDelimited()
        {
            var length = checked((int)ReadVarint());
            if (length < 0 || Position + length > _bytes.Length)
            {
                throw new InvalidDataException("The vector tile has a truncated field.");
            }

            var value = _bytes.Slice(Position, length);
            Position += length;
            return value;
        }

        internal void SkipField(int wireType)
        {
            switch (wireType)
            {
                case VarintWireType:
                    ReadVarint();
                    break;
                case Fixed64WireType:
                    Position += 8;
                    break;
                case LengthDelimitedWireType:
                    ReadLengthDelimited();
                    break;
                case Fixed32WireType:
                    Position += 4;
                    break;
                default:
                    throw new InvalidDataException("The vector tile has an unsupported protobuf wire type.");
            }

            if (Position > _bytes.Length)
            {
                throw new InvalidDataException("The vector tile has a truncated field.");
            }
        }

        private ulong ReadVarint()
        {
            ulong value = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (AtEnd)
                {
                    throw new InvalidDataException("The vector tile has a truncated varint.");
                }

                var current = _bytes[Position++];
                value |= (ulong)(current & 0x7F) << shift;
                if ((current & 0x80) == 0)
                {
                    return value;
                }
            }

            throw new InvalidDataException("The vector tile has an overlong varint.");
        }
    }

    private static void WriteLengthDelimited(Stream output, int field, ReadOnlySpan<byte> value)
    {
        WriteVarint(output, ((ulong)field << 3) | LengthDelimitedWireType);
        WriteVarint(output, (ulong)value.Length);
        output.Write(value);
    }

    private static void WriteVarint(Stream output, ulong value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        output.WriteByte((byte)value);
    }
}

internal readonly record struct NamedMvtTile(string LayerName, byte[] Tile);
