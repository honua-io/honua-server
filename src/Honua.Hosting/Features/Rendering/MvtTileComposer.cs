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
            var position = 0;
            var bytes = tile.Tile;
            while (position < bytes.Length)
            {
                var (field, wireType) = ReadKey(bytes, ref position);
                if (wireType != LengthDelimitedWireType || field != TileLayersField)
                {
                    SkipField(bytes, ref position, wireType);
                    continue;
                }

                var layer = ReadLengthDelimited(bytes, ref position);
                WriteLengthDelimited(output, TileLayersField, RenameLayer(layer, tile.LayerName));
            }
        }

        return output.ToArray();
    }

    private static byte[] RenameLayer(ReadOnlySpan<byte> layer, string name)
    {
        using var output = new MemoryStream(layer.Length + name.Length + 8);
        WriteLengthDelimited(output, LayerNameField, System.Text.Encoding.UTF8.GetBytes(name));
        var position = 0;
        while (position < layer.Length)
        {
            var start = position;
            var (field, wireType) = ReadKey(layer, ref position);
            SkipField(layer, ref position, wireType);
            if (field != LayerNameField)
            {
                output.Write(layer[start..position]);
            }
        }

        return output.ToArray();
    }

    private static (int Field, int WireType) ReadKey(ReadOnlySpan<byte> bytes, ref int position)
    {
        var key = ReadVarint(bytes, ref position);
        return ((int)(key >> 3), (int)(key & 0x7));
    }

    private static ReadOnlySpan<byte> ReadLengthDelimited(ReadOnlySpan<byte> bytes, ref int position)
    {
        var length = checked((int)ReadVarint(bytes, ref position));
        if (length < 0 || position + length > bytes.Length)
        {
            throw new InvalidDataException("The vector tile has a truncated field.");
        }

        var value = bytes.Slice(position, length);
        position += length;
        return value;
    }

    private static void SkipField(ReadOnlySpan<byte> bytes, ref int position, int wireType)
    {
        switch (wireType)
        {
            case VarintWireType:
                ReadVarint(bytes, ref position);
                break;
            case Fixed64WireType:
                position += 8;
                break;
            case LengthDelimitedWireType:
                ReadLengthDelimited(bytes, ref position);
                break;
            case Fixed32WireType:
                position += 4;
                break;
            default:
                throw new InvalidDataException("The vector tile has an unsupported protobuf wire type.");
        }

        if (position > bytes.Length)
        {
            throw new InvalidDataException("The vector tile has a truncated field.");
        }
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> bytes, ref int position)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (position >= bytes.Length)
            {
                throw new InvalidDataException("The vector tile has a truncated varint.");
            }

            var current = bytes[position++];
            value |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return value;
            }
        }

        throw new InvalidDataException("The vector tile has an overlong varint.");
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
