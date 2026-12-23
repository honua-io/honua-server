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

    private sealed record WkbReaderLimits
    {
        public required long MaxMemoryBytes { get; init; }
        public required long MaxWkbSize { get; init; }
        public required int MaxVertices { get; init; }
        public required int MaxRings { get; init; }
    }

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
        return new WkbReaderLimits
        {
            MaxMemoryBytes = maxMemoryBytes,
            MaxWkbSize = maxWkbSize,
            MaxVertices = maxVertices,
            MaxRings = maxRings
        };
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
            var scanner = new WkbRecordScanner(remaining, limits);
            if (!scanner.TryScanSingle())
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
    private ref struct WkbRecordScanner(ReadOnlySpan<byte> data, WkbReaderLimits limits)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private readonly WkbReaderLimits _limits = limits;
        private int _offset;
        private long _vertices;
        private long _rings;
        private bool _littleEndian;

        private readonly record struct WkbHeader(uint BaseType, int Ordinates);

        public string ErrorMessage { get; private set; } = "WKB payload could not be parsed.";

        public bool TryScanSingle()
        {
            if (!ScanGeometry(expectedType: null, depth: 0))
            {
                return false;
            }

            if (_offset > _limits.MaxWkbSize)
            {
                return Fail($"WKB geometry size ({_offset:N0} bytes) exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes).");
            }

            return true;
        }

        private bool ScanGeometry(uint? expectedType, int depth)
        {
            if (depth > BoundedGeometryNestingGuard.MaxWkbNestingDepth)
            {
                return Fail($"WKB geometry exceeds the maximum nesting depth of {BoundedGeometryNestingGuard.MaxWkbNestingDepth}.");
            }

            if (TryReadHeader(expectedType) is not { } header)
            {
                return false;
            }

            return header.BaseType switch
            {
                1 => ScanPoint(header.Ordinates),
                2 => ScanSequence(header.Ordinates),
                3 => ScanPolygon(header.Ordinates),
                4 or 5 or 6 or 7 => ScanCollection(header.BaseType, depth),
                _ => Fail("WKB payload contains an unsupported geometry type.")
            };
        }

        private WkbHeader? TryReadHeader(uint? expectedType)
        {
            if (!TryReadByteOrder() || ReadUInt32OrNull() is not { } rawType)
            {
                return null;
            }

            var typeWithoutFlags = rawType & ~EwkbFlagMask;
            var isoDimension = typeWithoutFlags / 1000;
            var baseType = typeWithoutFlags % 1000;
            if (isoDimension > 3 || baseType is < 1 or > 7 || (expectedType.HasValue && baseType != expectedType.Value))
            {
                Fail("WKB payload contains an unsupported geometry type.");
                return null;
            }

            if ((rawType & EwkbSridFlag) != 0 && !TrySkipBytes(sizeof(int)))
            {
                Fail("WKB payload is truncated.");
                return null;
            }

            if (_offset > _limits.MaxWkbSize)
            {
                Fail($"WKB geometry size exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes).");
                return null;
            }

            var hasZ = isoDimension == 0 ? (rawType & EwkbZFlag) != 0 : isoDimension is 1 or 3;
            var hasM = isoDimension == 0 ? (rawType & EwkbMFlag) != 0 : isoDimension is 2 or 3;
            return new WkbHeader(baseType, 2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0));
        }

        private bool TryReadByteOrder()
        {
            if (_offset >= _data.Length)
            {
                return Fail("WKB payload is truncated.");
            }

            var byteOrder = _data[_offset++];
            if (byteOrder is not (0 or 1))
            {
                return Fail("WKB payload contains an invalid byte order.");
            }

            _littleEndian = byteOrder == 1;
            return true;
        }

        private bool ScanPoint(int ordinates)
        {
            if (!TrySkipBytes(ordinates * sizeof(double)))
            {
                return Fail("WKB payload is truncated.");
            }

            return CheckVertexAndSize(1);
        }

        private bool ScanSequence(int ordinates)
        {
            if (ReadUInt32OrNull() is not { } pointCount)
            {
                return Fail("WKB payload is truncated.");
            }

            var byteCount = (ulong)pointCount * (ulong)ordinates * sizeof(double);
            if (byteCount > (ulong)(_data.Length - _offset))
            {
                return Fail("WKB payload is truncated.");
            }

            if (!CheckVertexAndSize(pointCount))
            {
                return false;
            }

            _offset += (int)byteCount;
            return _offset <= _limits.MaxWkbSize
                || Fail($"WKB geometry size exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes).");
        }

        private bool ScanPolygon(int ordinates)
        {
            if (ReadUInt32OrNull() is not { } ringCount)
            {
                return Fail("WKB payload is truncated.");
            }

            if (ringCount > (uint)((_data.Length - _offset) / sizeof(uint)))
            {
                return Fail("WKB payload is truncated.");
            }

            if (ringCount > _limits.MaxRings - _rings)
            {
                return Fail($"WKB geometry ring count exceeds maximum allowed ({_limits.MaxRings:N0}).");
            }

            _rings += ringCount;
            for (uint r = 0; r < ringCount; r++)
            {
                if (!ScanSequence(ordinates))
                {
                    return false;
                }
            }

            return true;
        }

        private bool ScanCollection(uint baseType, int depth)
        {
            if (ReadUInt32OrNull() is not { } count
                || count > (uint)((_data.Length - _offset) / 5))
            {
                return Fail("WKB payload is truncated.");
            }

            uint? childExpected = baseType == 7 ? null : baseType - 3;
            for (uint i = 0; i < count; i++)
            {
                if (!ScanGeometry(childExpected, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        private bool CheckVertexAndSize(long addedVertices)
        {
            if (addedVertices > _limits.MaxVertices - _vertices)
            {
                return Fail($"WKB geometry vertex count exceeds maximum allowed ({_limits.MaxVertices:N0}).");
            }

            _vertices += addedVertices;
            return _offset <= _limits.MaxWkbSize
                || Fail($"WKB geometry size exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes).");
        }

        private uint? ReadUInt32OrNull()
        {
            if (_data.Length - _offset < sizeof(uint))
            {
                return null;
            }

            var slice = _data.Slice(_offset, sizeof(uint));
            _offset += sizeof(uint);
            return _littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(slice)
                : BinaryPrimitives.ReadUInt32BigEndian(slice);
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
