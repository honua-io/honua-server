// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Numerics;

namespace Honua.Infrastructure.Services;

// XXH64 with seed 0: the hash Parquet Bloom filters apply to a value's plain encoding.
internal static class XxHash64
{
    private const ulong Prime1 = 0x9E3779B185EBCA87UL;
    private const ulong Prime2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong Prime3 = 0x165667B19E3779F9UL;
    private const ulong Prime4 = 0x85EBCA77C2B2AE63UL;
    private const ulong Prime5 = 0x27D4EB2F165667C5UL;

    public static ulong Hash(ReadOnlySpan<byte> data)
    {
        var stripeBytes = data.Length - (data.Length % 32);
        var hash = stripeBytes > 0 ? HashStripes(data[..stripeBytes]) : Prime5;
        hash = unchecked(hash + (ulong)data.Length);
        return Finalize(ProcessTail(hash, data[stripeBytes..]));
    }

    private static ulong HashStripes(ReadOnlySpan<byte> stripes)
    {
        var v1 = unchecked(Prime1 + Prime2);
        var v2 = Prime2;
        var v3 = 0UL;
        var v4 = unchecked(0UL - Prime1);
        var remaining = stripes;
        while (remaining.Length >= 32)
        {
            v1 = Round(v1, BinaryPrimitives.ReadUInt64LittleEndian(remaining));
            v2 = Round(v2, BinaryPrimitives.ReadUInt64LittleEndian(remaining[8..]));
            v3 = Round(v3, BinaryPrimitives.ReadUInt64LittleEndian(remaining[16..]));
            v4 = Round(v4, BinaryPrimitives.ReadUInt64LittleEndian(remaining[24..]));
            remaining = remaining[32..];
        }

        var hash = unchecked(BitOperations.RotateLeft(v1, 1) + BitOperations.RotateLeft(v2, 7)
            + BitOperations.RotateLeft(v3, 12) + BitOperations.RotateLeft(v4, 18));
        hash = MergeRound(hash, v1);
        hash = MergeRound(hash, v2);
        hash = MergeRound(hash, v3);
        return MergeRound(hash, v4);
    }

    private static ulong ProcessTail(ulong hash, ReadOnlySpan<byte> remaining)
    {
        unchecked
        {
            while (remaining.Length >= 8)
            {
                hash ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(remaining));
                hash = (BitOperations.RotateLeft(hash, 27) * Prime1) + Prime4;
                remaining = remaining[8..];
            }

            if (remaining.Length >= 4)
            {
                hash ^= BinaryPrimitives.ReadUInt32LittleEndian(remaining) * Prime1;
                hash = (BitOperations.RotateLeft(hash, 23) * Prime2) + Prime3;
                remaining = remaining[4..];
            }

            foreach (var value in remaining)
            {
                hash ^= value * Prime5;
                hash = BitOperations.RotateLeft(hash, 11) * Prime1;
            }

            return hash;
        }
    }

    private static ulong Finalize(ulong hash)
    {
        unchecked
        {
            hash ^= hash >> 33;
            hash *= Prime2;
            hash ^= hash >> 29;
            hash *= Prime3;
            hash ^= hash >> 32;
            return hash;
        }
    }

    private static ulong Round(ulong accumulator, ulong input)
        => unchecked(BitOperations.RotateLeft(accumulator + (input * Prime2), 31) * Prime1);

    private static ulong MergeRound(ulong accumulator, ulong value)
        => unchecked(((accumulator ^ Round(0, value)) * Prime1) + Prime4);
}
