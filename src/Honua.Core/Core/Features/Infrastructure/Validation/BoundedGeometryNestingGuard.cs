// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;

namespace Honua.Core.Features.Infrastructure.Validation;

public static class BoundedGeometryNestingGuard
{
    public const int MaxWktNestingDepth = 32;
    public const int MaxWkbNestingDepth = 32;

    public static void EnsureWktNestingDepth(string wkt, string description)
    {
        ArgumentNullException.ThrowIfNull(wkt);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);

        var depth = 0;
        foreach (var ch in wkt)
        {
            depth = UpdateParenDepth(depth, ch, description);
            if (depth < 0)
            {
                throw new ArgumentException($"{description} has unbalanced parentheses.");
            }
        }
    }

    public static void EnsureWkbNestingDepth(ReadOnlySpan<byte> wkb, string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);

        if (wkb.IsEmpty)
        {
            return;
        }

        var scanner = new WkbNestingScanner(wkb);
        var failure = scanner.Scan(MaxWkbNestingDepth);
        switch (failure)
        {
            case WkbScanFailure.None:
                return;
            case WkbScanFailure.DepthExceeded:
                throw new ArgumentException(
                    $"{description} exceeds the maximum nesting depth of {MaxWkbNestingDepth}.");
            case WkbScanFailure.InvalidByteOrder:
                throw new ArgumentException($"{description} contains an invalid WKB byte order.");
            case WkbScanFailure.UnsupportedType:
                throw new ArgumentException($"{description} contains an unsupported WKB geometry type.");
            default:
                throw new ArgumentException($"{description} contains malformed WKB data.");
        }
    }

    private static int UpdateParenDepth(int depth, char ch, string description)
    {
        if (ch == '(')
        {
            var nextDepth = depth + 1;
            if (nextDepth > MaxWktNestingDepth)
            {
                throw new ArgumentException(
                    $"{description} exceeds the maximum nesting depth of {MaxWktNestingDepth}.");
            }

            return nextDepth;
        }

        return ch == ')' ? depth - 1 : depth;
    }

    private enum WkbByteOrder : byte
    {
        BigEndian = 0,
        LittleEndian = 1,
    }

    private enum WkbScanFailure : byte
    {
        None = 0,
        DepthExceeded = 1,
        InvalidByteOrder = 2,
        UnsupportedType = 3,
        Malformed = 4,
    }

    private ref struct WkbNestingScanner(ReadOnlySpan<byte> wkb)
    {
        private const uint EwkbZFlag = 0x80000000u;
        private const uint EwkbMFlag = 0x40000000u;
        private const uint EwkbSridFlag = 0x20000000u;
        private const uint EwkbFlagMask = EwkbZFlag | EwkbMFlag | EwkbSridFlag;

        private readonly ReadOnlySpan<byte> _wkb = wkb;
        private int _offset;
        private WkbScanFailure _failure;

        public WkbScanFailure Scan(int maxDepth)
        {
            _ = ScanGeometry(expectedType: null, depth: 0, maxDepth);
            return _failure;
        }

        private bool ScanGeometry(uint? expectedType, int depth, int maxDepth)
        {
            if (depth > maxDepth)
            {
                _failure = WkbScanFailure.DepthExceeded;
                return false;
            }

            if (ReadHeader(expectedType) is not { } header)
            {
                return false;
            }

            return header.BaseType switch
            {
                1 => SkipBytes(header.OrdinateCount * sizeof(double)),
                2 => SkipCoordinateSequence(header.OrdinateCount, header.ByteOrder),
                3 => SkipPolygon(header),
                4 or 5 or 6 or 7 => ScanCollection(header, depth, maxDepth),
                _ => Fail(WkbScanFailure.UnsupportedType)
            };
        }

        private WkbHeader? ReadHeader(uint? expectedType)
        {
            if (_offset >= _wkb.Length)
            {
                _failure = WkbScanFailure.Malformed;
                return null;
            }

            var rawByteOrder = _wkb[_offset++];
            if (rawByteOrder is not (0 or 1))
            {
                _failure = WkbScanFailure.InvalidByteOrder;
                return null;
            }

            var byteOrder = (WkbByteOrder)rawByteOrder;
            if (ReadUInt32(byteOrder) is not { } rawType)
            {
                _failure = WkbScanFailure.Malformed;
                return null;
            }

            if (TryResolveBaseType(rawType, expectedType) is not { } baseType)
            {
                _failure = WkbScanFailure.UnsupportedType;
                return null;
            }

            if ((rawType & EwkbSridFlag) != 0 && !SkipBytes(sizeof(int)))
            {
                return null;
            }

            return BuildHeader(rawType, baseType, byteOrder);
        }

        private static uint? TryResolveBaseType(uint rawType, uint? expectedType)
        {
            var typeWithoutFlags = rawType & ~EwkbFlagMask;
            var isoDimension = typeWithoutFlags / 1000;
            if (isoDimension > 3)
            {
                return null;
            }

            // Writers such as GeometryWkbWriter emit both ISO dimension offsets (+1000/+2000/+3000)
            // and matching EWKB Z/M bits when writing EWKB with SRID. Reject only conflicting combinations.
            var ewkbDimension = ((rawType & EwkbZFlag) != 0 ? 1u : 0u)
                | ((rawType & EwkbMFlag) != 0 ? 2u : 0u);
            if (isoDimension > 0 && ewkbDimension > 0 && isoDimension != ewkbDimension)
            {
                return null;
            }

            var baseType = typeWithoutFlags % 1000;
            return baseType is >= 1 and <= 7
                && (!expectedType.HasValue || baseType == expectedType.Value)
                ? baseType
                : null;
        }

        private static WkbHeader BuildHeader(uint rawType, uint baseType, WkbByteOrder byteOrder)
        {
            var isoDimension = (rawType & ~EwkbFlagMask) / 1000;
            var hasZ = isoDimension == 0 ? (rawType & EwkbZFlag) != 0 : isoDimension is 1 or 3;
            var hasM = isoDimension == 0 ? (rawType & EwkbMFlag) != 0 : isoDimension is 2 or 3;
            var ordinateCount = 2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0);
            return new WkbHeader(baseType, ordinateCount, byteOrder);
        }

        private bool SkipPolygon(WkbHeader header)
        {
            var ringCount = ReadUInt32(header.ByteOrder);
            if (!ringCount.HasValue || ringCount.Value > (uint)((_wkb.Length - _offset) / sizeof(uint)))
            {
                return Fail(WkbScanFailure.Malformed);
            }

            for (uint ring = 0; ring < ringCount.Value; ring++)
            {
                if (!SkipCoordinateSequence(header.OrdinateCount, header.ByteOrder))
                {
                    return false;
                }
            }

            return true;
        }

        private bool ScanCollection(WkbHeader header, int depth, int maxDepth)
        {
            var count = ReadUInt32(header.ByteOrder);
            if (!count.HasValue || count.Value > (uint)((_wkb.Length - _offset) / 5))
            {
                return Fail(WkbScanFailure.Malformed);
            }

            uint? childExpected = header.BaseType == 7 ? null : header.BaseType - 3;
            for (uint i = 0; i < count.Value; i++)
            {
                if (!ScanGeometry(childExpected, depth + 1, maxDepth))
                {
                    return false;
                }
            }

            return true;
        }

        private bool SkipCoordinateSequence(int ordinateCount, WkbByteOrder byteOrder)
        {
            var pointCount = ReadUInt32(byteOrder);
            if (!pointCount.HasValue)
            {
                return Fail(WkbScanFailure.Malformed);
            }

            var byteCount = (ulong)pointCount.Value * (ulong)ordinateCount * sizeof(double);
            if (byteCount > (ulong)(_wkb.Length - _offset))
            {
                return Fail(WkbScanFailure.Malformed);
            }

            _offset += (int)byteCount;
            return true;
        }

        private bool SkipBytes(int count)
        {
            if (count < 0 || _wkb.Length - _offset < count)
            {
                return Fail(WkbScanFailure.Malformed);
            }

            _offset += count;
            return true;
        }

        private bool Fail(WkbScanFailure failure)
        {
            _failure = failure;
            return false;
        }

        private uint? ReadUInt32(WkbByteOrder byteOrder)
        {
            if (_wkb.Length - _offset < sizeof(uint))
            {
                return null;
            }

            var slice = _wkb.Slice(_offset, sizeof(uint));
            _offset += sizeof(uint);
            return byteOrder == WkbByteOrder.LittleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(slice)
                : BinaryPrimitives.ReadUInt32BigEndian(slice);
        }
    }

    private readonly record struct WkbHeader(uint BaseType, int OrdinateCount, WkbByteOrder ByteOrder);
}
