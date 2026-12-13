// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services.FileGdb;

internal static class GdbVarInt
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ReadVarUInt(BinaryReader reader)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            var b = reader.ReadByte();
            if (shift == 63 && (b & 0x7F) > 1)
            {
                throw new InvalidDataException("VarUInt exceeds 64-bit range.");
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                break;
            }

            shift += 7;
            if (shift > 63)
            {
                throw new InvalidDataException("VarUInt exceeds 64-bit range.");
            }
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ReadVarUInt(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong result = 0;
        var shift = 0;
        while (offset < data.Length)
        {
            var b = data[offset++];
            if (shift == 63 && (b & 0x7F) > 1)
            {
                throw new InvalidDataException("VarUInt exceeds 64-bit range.");
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
            if (shift > 63)
            {
                throw new InvalidDataException("VarUInt exceeds 64-bit range.");
            }
        }

        throw new InvalidDataException("Unexpected end of data reading VarUInt.");
    }

    // Signed varints are sign-magnitude, not zigzag: the first byte carries a continuation bit,
    // a sign bit (0x40) and six magnitude bits; later bytes carry seven magnitude bits each.
    public static long ReadVarInt(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset >= data.Length)
        {
            throw new InvalidDataException("Unexpected end of data reading VarInt.");
        }

        var first = data[offset++];
        var negative = (first & 0x40) != 0;
        ulong magnitude = (ulong)(first & 0x3F);
        if ((first & 0x80) != 0)
        {
            var high = ReadVarUInt(data, ref offset);
            const ulong maxHigh = (ulong)long.MaxValue >> 6;
            if (high > maxHigh)
            {
                if (negative && high == (1UL << 57) && magnitude == 0)
                {
                    return long.MinValue;
                }

                throw new InvalidDataException("VarInt exceeds 64-bit signed range.");
            }

            magnitude |= high << 6;
        }

        return negative ? -(long)magnitude : (long)magnitude;
    }
}
