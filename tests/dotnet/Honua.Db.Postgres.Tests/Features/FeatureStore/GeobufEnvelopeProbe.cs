// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

internal static class GeobufEnvelopeProbe
{
    public static (List<string> Keys, int FeatureCount) ReadEnvelope(byte[] bytes)
    {
        var keys = new List<string>();
        var featureCount = 0;
        var pos = 0;
        while (pos < bytes.Length)
        {
            var (field, wire, nextPos) = ReadFieldHeader(bytes, pos);
            pos = nextPos;
            if (wire == 2)
            {
                var (len, bodyStart) = ReadVarint(bytes, pos);
                if (field == 1)
                {
                    keys.Add(Encoding.UTF8.GetString(bytes, bodyStart, (int)len));
                }
                else if (field == 4)
                {
                    featureCount += CountFeatures(bytes.AsSpan(bodyStart, (int)len));
                }

                pos = bodyStart + (int)len;
            }
            else
            {
                pos = SkipNonDelimitedValue(bytes, pos, wire);
            }
        }

        return (keys, featureCount);
    }

    private static int CountFeatures(ReadOnlySpan<byte> collection)
    {
        var count = 0;
        var pos = 0;
        while (pos < collection.Length)
        {
            var (field, wire, nextPos) = ReadFieldHeader(collection, pos);
            pos = nextPos;
            if (wire == 2)
            {
                var (len, bodyStart) = ReadVarint(collection, pos);
                if (field == 1)
                {
                    count++;
                }

                pos = bodyStart + (int)len;
            }
            else
            {
                pos = SkipNonDelimitedValue(collection, pos, wire);
            }
        }

        return count;
    }

    private static (int Field, int Wire, int NextPos) ReadFieldHeader(ReadOnlySpan<byte> data, int pos)
    {
        var (tag, nextPos) = ReadVarint(data, pos);
        return ((int)(tag >> 3), (int)(tag & 0x7), nextPos);
    }

    private static int SkipNonDelimitedValue(ReadOnlySpan<byte> data, int pos, int wire)
        => wire switch
        {
            0 => ReadVarint(data, pos).NextPos,
            1 => pos + 8,
            5 => pos + 4,
            _ => throw new InvalidDataException($"Unexpected protobuf wire type {wire}.")
        };

    private static (ulong Value, int NextPos) ReadVarint(ReadOnlySpan<byte> data, int pos)
    {
        ulong result = 0;
        var shift = 0;
        while (pos < data.Length)
        {
            if (shift >= 64)
            {
                throw new InvalidDataException("Protobuf varint exceeds 64 bits.");
            }

            var b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return (result, pos);
            }

            shift += 7;
        }

        throw new InvalidDataException("Truncated protobuf varint.");
    }
}
