// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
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
            yield return ReadNextFeature(buffer, reader, new WkbRecord(recordIndex, resolvedLimits));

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

    // A geometry over a limit has a known length, so only its own row is unreadable and reading continues after it.
    private static IFeature ReadNextFeature(NonClosingMemoryStream buffer, WKBReader reader, WkbRecord record)
    {
        var start = buffer.Position;
        var scanner = new WkbRecordScanner(buffer.GetBuffer().AsSpan((int)start, (int)(buffer.Length - start)), record.Limits);
        if (!scanner.TryScanSingle())
        {
            throw new InvalidDataException(scanner.ErrorMessage);
        }

        if (scanner.LimitViolation is { } violation)
        {
            buffer.Position = start + scanner.Length;
            return new UnreadableSourceFeature(record.Index, violation);
        }

        try
        {
            return new Feature(reader.Read(buffer), new AttributesTable());
        }
        catch (Exception ex) when (ex is ParseException or FormatException or ArgumentException or EndOfStreamException or System.IO.IOException)
        {
            throw new InvalidDataException(
                "WKB payload could not be parsed. Expected one or more concatenated WKB/EWKB geometries.",
                ex);
        }
    }

    private readonly record struct WkbRecord(int Index, WkbReaderLimits Limits);

    // Scans one WKB/EWKB geometry directly on the byte buffer so size, vertex, ring, and
    // nesting limits reject oversized payloads before WKBReader allocates NTS objects. A size, vertex or
    // ring limit is reported once the end of the geometry is known; anything else ends the scan.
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

        public string? LimitViolation { get; private set; }

        public readonly int Length => _offset;

        public bool TryScanSingle()
        {
            if (!ScanGeometry(expectedType: null, depth: 0))
            {
                return false;
            }

            if (_offset > _limits.MaxWkbSize)
            {
                LimitViolation ??= $"WKB geometry size ({_offset:N0} bytes) exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes).";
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

            CountVertices(1);
            return true;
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

            CountVertices(pointCount);
            _offset += (int)byteCount;
            return true;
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

            _rings += ringCount;
            if (_rings > _limits.MaxRings)
            {
                LimitViolation ??= $"WKB geometry ring count exceeds maximum allowed ({_limits.MaxRings:N0}).";
            }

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

        private void CountVertices(long addedVertices)
        {
            _vertices += addedVertices;
            if (_vertices > _limits.MaxVertices)
            {
                LimitViolation ??= $"WKB geometry vertex count exceeds maximum allowed ({_limits.MaxVertices:N0}).";
            }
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
