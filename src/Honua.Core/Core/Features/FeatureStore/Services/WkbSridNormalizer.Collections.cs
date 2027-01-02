// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Services;

public static partial class WkbSridNormalizer
{
    private const int MinimumWkbHeaderBytes = 5;

    internal static IReadOnlyList<byte[]>? ExtractCollectionGeometries(byte[] wkb)
    {
        ArgumentNullException.ThrowIfNull(wkb);

        var normalized = RemoveEmbeddedSrid(wkb);
        ReadOnlySpan<byte> input = normalized;
        if (ReadCollectionHeader(input) is not { } header)
        {
            return null;
        }

        var offset = header.Offset;
        var parts = new byte[header.GeometryCount][];
        for (uint i = 0; i < header.GeometryCount; i++)
        {
            var childStart = offset;
            var sridBytesRemoved = 0;
            var hasZ = false;
            var hasM = false;
            if (!TryInspectGeometry(input, ref offset, ref sridBytesRemoved, ref hasZ, ref hasM, header.ExpectedChildType, depth: 1))
            {
                return null;
            }

            parts[i] = input[childStart..offset].ToArray();
        }

        return offset == input.Length ? parts : null;
    }

    private static (uint GeometryCount, uint? ExpectedChildType, int Offset)? ReadCollectionHeader(ReadOnlySpan<byte> input)
    {
        var offset = 0;
        if (!TryReadByteOrder(input, ref offset, out var littleEndian) ||
            !TryReadUInt32(input, ref offset, littleEndian, out var rawType) ||
            (rawType & EwkbSridFlag) != 0 ||
            !TryResolveType(rawType, out var geometryType, out _) ||
            geometryType is not (4 or 5 or 6 or 7) ||
            !TryReadUInt32(input, ref offset, littleEndian, out var geometryCount))
        {
            return null;
        }

        var remainingBytes = input.Length - offset;
        if (geometryCount > (uint)(remainingBytes / MinimumWkbHeaderBytes))
        {
            return null;
        }

        uint? expectedChildType = geometryType == 7 ? null : geometryType - 3;
        return (geometryCount, expectedChildType, offset);
    }
}
