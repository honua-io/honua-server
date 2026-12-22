// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services;

internal static class WkbFormatReader
{
    private const int CopyBufferSize = 64 * 1024;
    private const uint EwkbZFlag = 0x80000000u;
    private const uint EwkbMFlag = 0x40000000u;
    private const uint EwkbSridFlag = 0x20000000u;
    private const uint EwkbFlagMask = EwkbZFlag | EwkbMFlag | EwkbSridFlag;

    private readonly record struct WkbReaderLimits(long MaxMemoryBytes, long MaxWkbSize, int MaxVertices, int MaxRings);

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, ImportLimits.Default, cancellationToken);

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        ImportLimits? limits,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var resolvedLimits = ResolveLimits(limits);
        using var buffer = await CopyBoundedAsync(stream, resolvedLimits.MaxMemoryBytes, cancellationToken).ConfigureAwait(false);
        if (buffer.Length == 0)
        {
            yield break;
        }

        buffer.Position = 0;
        var reader = new WKBReader { HandleSRID = true };
        var recordIndex = 0;

        while (buffer.Position < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (geometry, progressed) = ReadNextGeometry(buffer, reader, resolvedLimits);
            if (!progressed)
            {
                break;
            }

            if (geometry != null)
            {
                yield return new Feature(geometry, new AttributesTable());
            }

            if (++recordIndex % 256 == 0)
            {
                await Task.Yield();
            }
        }
    }

    private static WkbReaderLimits ResolveLimits(ImportLimits? limits)
    {
        var effective = limits ?? ImportLimits.Default;
        var maxMemoryBytes = effective.MaxMemoryBytes > 0 ? effective.MaxMemoryBytes : ImportLimits.Default.MaxMemoryBytes;
        var maxWkbSize = effective.MaxWkbSize > 0 ? effective.MaxWkbSize : ImportLimits.Default.MaxWkbSize;
        var maxVertices = effective.MaxVertices > 0 ? effective.MaxVertices : ImportLimits.Default.MaxVertices;
        var maxRings = effective.MaxRings > 0 ? effective.MaxRings : ImportLimits.Default.MaxRings;
        return new WkbReaderLimits(maxMemoryBytes, maxWkbSize, maxVertices, maxRings);
    }

    private static (NtsGeometry? Geometry, bool Progressed) ReadNextGeometry(
        NonClosingMemoryStream buffer,
        WKBReader reader,
        WkbReaderLimits limits)
    {
        var positionBefore = buffer.Position;
        if (buffer.TryGetBuffer(out var segment))
        {
            var remaining = segment.AsSpan((int)positionBefore);
            var scanner = new WkbRecordScanner(remaining);
            if (!scanner.TryScanSingle(limits))
            {
                throw new InvalidDataException(scanner.ErrorMessage);
            }
        }

        NtsGeometry geometry;
        try
        {
            geometry = reader.Read(buffer);
        }
        catch (Exception ex) when (ex is ParseException or FormatException or ArgumentException or EndOfStreamException or System.IO.IOException)
        {
            throw new InvalidDataException(
                "WKB payload could not be parsed. Expected one or more concatenated WKB/EWKB geometries.",
                ex);
        }

        var geometryBytes = buffer.Position - positionBefore;
        if (geometryBytes <= 0)
        {
            return (null, false);
        }

        if (geometryBytes > limits.MaxWkbSize)
        {
            throw new InvalidDataException(
                $"WKB geometry size ({geometryBytes:N0} bytes) exceeds maximum allowed ({limits.MaxWkbSize:N0} bytes).");
        }

        return (geometry, true);
    }

    // Scans one WKB/EWKB geometry directly on the byte buffer so size, vertex, ring, and
    // nesting limits reject oversized payloads before WKBReader allocates NTS objects.
    private ref struct WkbRecordScanner(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;
        private long _vertices;
        private long _rings;

        public string ErrorMessage { get; private set; } = "WKB payload could not be parsed.";

        public bool TryScanSingle(WkbReaderLimits limits)
        {
            if (!ScanGeometry(expectedType: null, depth: 0, limits))
            {
                return false;
            }

            if (_offset > limits.MaxWkbSize)
            {
                return Fail($"WKB geometry size ({_offset:N0} bytes) exceeds maximum allowed ({limits.MaxWkbSize:N0} bytes).");
            }

            return true;
        }

        private bool ScanGeometry(uint? expectedType, int depth, WkbReaderLimits limits)
        {
            if (depth > BoundedGeometryNestingGuard.MaxWkbNestingDepth)
            {
                return Fail($"WKB geometry exceeds the maximum nesting depth of {BoundedGeometryNestingGuard.MaxWkbNestingDepth}.");
            }

            if (_offset >= _data.Length)
            {
                return Fail("WKB payload is truncated.");
            }

            var byteOrder = _data[_offset++];
            if (byteOrder is not (0 or 1))
            {
                return Fail("WKB payload contains an invalid byte order.");
            }

            var littleEndian = byteOrder == 1;
            if (!TryReadUInt32(littleEndian, out var rawType))
            {
                return Fail("WKB payload is truncated.");
            }

            var typeWithoutFlags = rawType & ~EwkbFlagMask;
            var isoDimension = typeWithoutFlags / 1000;
            var baseType = typeWithoutFlags % 1000;
            if (isoDimension > 3 || baseType is < 1 or > 7 || (expectedType.HasValue && baseType != expectedType.Value))
            {
                return Fail("WKB payload contains an unsupported geometry type.");
            }

            if ((rawType & EwkbSridFlag) != 0 && !TrySkipBytes(sizeof(int)))
            {
                return Fail("WKB payload is truncated.");
            }

            var hasZ = isoDimension == 0 ? (rawType & EwkbZFlag) != 0 : isoDimension is 1 or 3;
            var hasM = isoDimension == 0 ? (rawType & EwkbMFlag) != 0 : isoDimension is 2 or 3;
            var ordinates = 2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0);

            if (_offset > limits.MaxWkbSize)
            {
                return Fail($"WKB geometry size exceeds maximum allowed ({limits.MaxWkbSize:N0} bytes).");
            }

            return baseType switch
            {
                1 => ScanPoint(ordinates, limits),
                2 => ScanSequence(ordinates, littleEndian, limits),
                3 => ScanPolygon(ordinates, littleEndian, limits),
                4 or 5 or 6 or 7 => ScanCollection(baseType, depth, littleEndian, limits),
                _ => Fail("WKB payload contains an unsupported geometry type.")
            };
        }

        private bool ScanPoint(int ordinates, WkbReaderLimits limits)
        {
            if (!TrySkipBytes(ordinates * sizeof(double)))
            {
                return Fail("WKB payload is truncated.");
            }

            return CheckVertexAndSize(1, limits);
        }

        private bool ScanSequence(int ordinates, bool littleEndian, WkbReaderLimits limits)
        {
            if (!TryReadUInt32(littleEndian, out var pointCount))
            {
                return Fail("WKB payload is truncated.");
            }

            var byteCount = (ulong)pointCount * (ulong)ordinates * sizeof(double);
            if (byteCount > (ulong)(_data.Length - _offset))
            {
                return Fail("WKB payload is truncated.");
            }

            if (!CheckVertexAndSize(pointCount, limits))
            {
                return false;
            }

            _offset += (int)byteCount;
            return _offset <= limits.MaxWkbSize
                || Fail($"WKB geometry size exceeds maximum allowed ({limits.MaxWkbSize:N0} bytes).");
        }

        private bool ScanPolygon(int ordinates, bool littleEndian, WkbReaderLimits limits)
        {
            if (!TryReadUInt32(littleEndian, out var ringCount))
            {
                return Fail("WKB payload is truncated.");
            }

            if (ringCount > (uint)((_data.Length - _offset) / sizeof(uint)))
            {
                return Fail("WKB payload is truncated.");
            }

            if (ringCount > limits.MaxRings - _rings)
            {
                return Fail($"WKB geometry ring count exceeds maximum allowed ({limits.MaxRings:N0}).");
            }

            _rings += ringCount;
            for (uint r = 0; r < ringCount; r++)
            {
                if (!ScanSequence(ordinates, littleEndian, limits))
                {
                    return false;
                }
            }

            return true;
        }

        private bool ScanCollection(uint baseType, int depth, bool littleEndian, WkbReaderLimits limits)
        {
            if (!TryReadUInt32(littleEndian, out var count)
                || count > (uint)((_data.Length - _offset) / 5))
            {
                return Fail("WKB payload is truncated.");
            }

            uint? childExpected = baseType == 7 ? null : baseType - 3;
            for (uint i = 0; i < count; i++)
            {
                if (!ScanGeometry(childExpected, depth + 1, limits))
                {
                    return false;
                }
            }

            return true;
        }

        private bool CheckVertexAndSize(long addedVertices, WkbReaderLimits limits)
        {
            if (addedVertices > limits.MaxVertices - _vertices)
            {
                return Fail($"WKB geometry vertex count exceeds maximum allowed ({limits.MaxVertices:N0}).");
            }

            _vertices += addedVertices;
            return _offset <= limits.MaxWkbSize
                || Fail($"WKB geometry size exceeds maximum allowed ({limits.MaxWkbSize:N0} bytes).");
        }

        private bool TryReadUInt32(bool littleEndian, out uint value)
        {
            if (_data.Length - _offset < sizeof(uint))
            {
                value = 0;
                return false;
            }

            var slice = _data.Slice(_offset, sizeof(uint));
            _offset += sizeof(uint);
            value = littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(slice)
                : BinaryPrimitives.ReadUInt32BigEndian(slice);
            return true;
        }

        private bool TrySkipBytes(int count)
        {
            if (count < 0 || _data.Length - _offset < count)
            {
                return false;
            }

            _offset += count;
            return true;
        }

        private bool Fail(string message)
        {
            ErrorMessage = message;
            return false;
        }
    }

    private static async Task<NonClosingMemoryStream> CopyBoundedAsync(
        Stream stream,
        long maxMemoryBytes,
        CancellationToken cancellationToken)
    {
        if (stream.CanSeek && stream.Length - stream.Position > maxMemoryBytes)
        {
            throw new InvalidDataException(
                $"WKB payload exceeds maximum buffered size of {maxMemoryBytes:N0} bytes.");
        }

        var buffer = new NonClosingMemoryStream();
        var chunk = new byte[CopyBufferSize];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (read > maxMemoryBytes - buffer.Length)
            {
                throw new InvalidDataException(
                    $"WKB payload exceeds maximum buffered size of {maxMemoryBytes:N0} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer;
    }

    private sealed class NonClosingMemoryStream : MemoryStream
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Usage",
            "CA2215:Dispose methods should call base class dispose",
            Justification = "Intentional: not disposing keeps the buffer usable across concatenated "
                + "reads; WKBReader.Read's BinaryReader must not close the shared buffer. The managed "
                + "byte array is reclaimed by the GC.")]
        protected override void Dispose(bool disposing)
        {
            // Intentionally do not dispose: keep the buffer usable across concatenated reads.
        }

        public override void Close()
        {
            // Intentionally no-op: BinaryReader.Dispose must not close the shared buffer.
        }
    }
}
