// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Buffers.Binary;
using FlatGeobuf;
using FlatGeobuf.Index;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

// The FlatGeobuf library allocates the header and each feature from their size prefixes and interior
// FlatBuffer vector lengths without bounds or cycle checks. Walking outer frames and interior tables
// first rejects truncated streams, out-of-bounds vectors, oversized geometries, and cyclic parts
// before FlatGeobuf.NTS allocates or recurses.
internal static class FlatGeobufStructure
{
    private const int MagicLength = 8;
    private const int SizePrefixLength = 4;
    private const int PreambleLength = MagicLength + SizePrefixLength;
    private const int CancellationCheckInterval = 4096;
    private const int MaxGeometryNestingDepth = 32;
    private const int MaxColumns = ushort.MaxValue;

    // Returns the stream position of the first feature, after the header and any spatial index.
    public static long Validate(Stream stream, CancellationToken cancellationToken, ImportLimits? limits = null)
    {
        var effective = limits ?? ImportLimits.Default;
        var maxVertices = effective.MaxVertices > 0 ? effective.MaxVertices : ImportLimits.Default.MaxVertices;
        var maxRings = effective.MaxRings > 0 ? effective.MaxRings : ImportLimits.Default.MaxRings;
        var maxFrameBytes = effective.MaxSingleFeatureBytes > 0
            ? effective.MaxSingleFeatureBytes
            : ImportLimits.Default.MaxSingleFeatureBytes;

        var start = stream.Position;
        var header = ReadHeader(stream, start, maxFrameBytes);
        var indexStart = start + PreambleLength + header.HeaderSize;
        var indexSize = IndexSize(header);
        if (indexSize > stream.Length - indexStart)
        {
            throw new InvalidDataException("The FlatGeobuf file is incomplete: it ends inside its spatial index.");
        }

        var featuresStart = indexStart + indexSize;
        var present = ValidateFeatures(
            stream,
            featuresStart,
            new FeatureBounds(maxVertices, maxRings, maxFrameBytes),
            cancellationToken);
        if (header.FeatureCount > 0 && present != header.FeatureCount)
        {
            throw new InvalidDataException(
                $"The FlatGeobuf file is incomplete: its header declares {header.FeatureCount:N0} features but {present:N0} are present.");
        }

        stream.Position = start;
        return featuresStart;
    }

    // Whether the declared header size fits in the stream and its interior FlatBuffer tables are valid.
    public static bool HeaderFits(Stream stream)
    {
        var start = stream.Position;
        try
        {
            Span<byte> preamble = stackalloc byte[PreambleLength];
            if (stream.ReadAtLeast(preamble, PreambleLength, throwOnEndOfStream: false) != PreambleLength)
            {
                return false;
            }

            var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(preamble[MagicLength..]);
            var remaining = stream.Length - start - PreambleLength;
            if (!HasValidMagic(preamble) || headerSize > remaining || headerSize > ImportLimits.Default.MaxSingleFeatureBytes)
            {
                return false;
            }

            ValidateHeaderFrameFromStream(stream, (int)headerSize);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        finally
        {
            stream.Position = start;
        }
    }

    private static DeclaredHeader ReadHeader(Stream stream, long start, long maxFrameBytes)
    {
        Span<byte> preamble = stackalloc byte[PreambleLength];
        if (stream.Length - start < PreambleLength || stream.ReadAtLeast(preamble, PreambleLength, throwOnEndOfStream: false) < PreambleLength)
        {
            throw new InvalidDataException("The FlatGeobuf file is incomplete: it is shorter than its header.");
        }

        if (!HasValidMagic(preamble))
        {
            throw new InvalidDataException("The file is not a FlatGeobuf file: it does not start with the FlatGeobuf signature.");
        }

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(preamble[MagicLength..]);
        if (headerSize > stream.Length - start - PreambleLength)
        {
            throw new InvalidDataException(
                $"The FlatGeobuf file is damaged or incomplete: its header declares {headerSize:N0} bytes but the file has {stream.Length - start:N0}.");
        }

        if (headerSize > maxFrameBytes)
        {
            throw new InvalidDataException(
                $"The FlatGeobuf header declares {headerSize:N0} bytes, exceeding the maximum allowed size of {maxFrameBytes:N0} bytes.");
        }

        ValidateHeaderFrameFromStream(stream, (int)headerSize);

        stream.Position = start;
        var header = Helpers.ReadHeader(stream);
        return new DeclaredHeader(headerSize, header.FeaturesCount, header.IndexNodeSize);
    }

    // The last byte is the patch version, which readers ignore.
    private static bool HasValidMagic(ReadOnlySpan<byte> preamble)
        => preamble[..(MagicLength - 1)].SequenceEqual(Constants.MagicBytes.AsSpan(0, MagicLength - 1));

    private static long IndexSize(DeclaredHeader header)
    {
        if (header.IndexNodeSize == 0 || header.FeatureCount == 0)
        {
            return 0;
        }

        if (header.IndexNodeSize < 2)
        {
            throw new InvalidDataException("The FlatGeobuf header is damaged: its spatial index node size is invalid.");
        }

        try
        {
            return (long)Math.Min(PackedRTree.CalcSize(header.FeatureCount, header.IndexNodeSize), long.MaxValue);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException(
                "The FlatGeobuf header is damaged: its spatial index size overflows.", ex);
        }
    }

    private static ulong ValidateFeatures(
        Stream stream,
        long featuresStart,
        FeatureBounds bounds,
        CancellationToken cancellationToken)
    {
        Span<byte> prefix = stackalloc byte[SizePrefixLength];
        var position = featuresStart;
        ulong count = 0;
        byte[]? rented = null;

        try
        {
            while (position < stream.Length)
            {
                if (count % CancellationCheckInterval == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                stream.Position = position;
                var remaining = stream.Length - position - SizePrefixLength;
                if (remaining < 0 || stream.ReadAtLeast(prefix, SizePrefixLength, throwOnEndOfStream: false) < SizePrefixLength)
                {
                    throw new InvalidDataException(
                        $"The FlatGeobuf file is incomplete: feature {count + 1:N0} is cut off. The file may have been cut off during copy.");
                }

                var featureSize = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
                if (featureSize > remaining)
                {
                    throw new InvalidDataException(
                        $"The FlatGeobuf file is incomplete: feature {count + 1:N0} is cut off. The file may have been cut off during copy.");
                }

                if (featureSize > bounds.MaxFrameBytes)
                {
                    throw new InvalidDataException(
                        $"The FlatGeobuf feature {count + 1:N0} declares {featureSize:N0} bytes, exceeding the maximum allowed size of {bounds.MaxFrameBytes:N0} bytes.");
                }

                var frameLength = (int)featureSize;
                if (rented is null || rented.Length < frameLength)
                {
                    if (rented is not null)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }

                    rented = ArrayPool<byte>.Shared.Rent(Math.Max(frameLength, 256));
                }

                var frameSpan = rented.AsSpan(0, frameLength);
                if (stream.ReadAtLeast(frameSpan, frameLength, throwOnEndOfStream: false) < frameLength)
                {
                    throw new InvalidDataException(
                        $"The FlatGeobuf file is incomplete: feature {count + 1:N0} is cut off. The file may have been cut off during copy.");
                }

                ValidateFeatureFrame(frameSpan, bounds, count + 1);

                position += SizePrefixLength + featureSize;
                count++;
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return count;
    }

    private static void ValidateHeaderFrameFromStream(Stream stream, int frameLength)
    {
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(frameLength, 1));
        try
        {
            var span = rented.AsSpan(0, frameLength);
            if (stream.ReadAtLeast(span, frameLength, throwOnEndOfStream: false) < frameLength)
            {
                throw new InvalidDataException("The FlatGeobuf file is incomplete: its header frame is cut off.");
            }

            ValidateHeaderFrame(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ValidateHeaderFrame(ReadOnlySpan<byte> frame)
    {
        var table = ReadRootTable(frame, "header");
        ValidateOptionalStringField(frame, table, 4, "header.name");
        ValidateOptionalVectorField(frame, table, 6, sizeof(double), 16, "header.envelope");
        ValidateOptionalScalarField(frame, table, 8, sizeof(byte), "header.geometry_type");
        ValidateOptionalScalarField(frame, table, 10, sizeof(byte), "header.has_z");
        ValidateOptionalScalarField(frame, table, 12, sizeof(byte), "header.has_m");
        ValidateOptionalScalarField(frame, table, 14, sizeof(byte), "header.has_t");
        ValidateOptionalScalarField(frame, table, 16, sizeof(byte), "header.has_tm");
        ValidateOptionalColumnVector(frame, table, 18, "header.columns");
        ValidateOptionalScalarField(frame, table, 20, sizeof(ulong), "header.features_count");
        ValidateOptionalScalarField(frame, table, 22, sizeof(ushort), "header.index_node_size");
        if (TryReadIndirectTable(frame, table, 24, "header.crs", out var crsTable))
        {
            ValidateCrsTable(frame, crsTable);
        }

        ValidateOptionalStringField(frame, table, 26, "header.title");
        ValidateOptionalStringField(frame, table, 28, "header.description");
        ValidateOptionalStringField(frame, table, 30, "header.metadata");
    }

    private static void ValidateCrsTable(ReadOnlySpan<byte> frame, FlatBufferTable table)
    {
        ValidateOptionalStringField(frame, table, 4, "crs.org");
        ValidateOptionalScalarField(frame, table, 6, sizeof(int), "crs.code");
        ValidateOptionalStringField(frame, table, 8, "crs.name");
        ValidateOptionalStringField(frame, table, 10, "crs.description");
        ValidateOptionalStringField(frame, table, 12, "crs.wkt");
        ValidateOptionalStringField(frame, table, 14, "crs.code_string");
    }

    private static void ValidateColumnTable(ReadOnlySpan<byte> frame, FlatBufferTable table, string context)
    {
        ValidateOptionalStringField(frame, table, 4, context);
        ValidateOptionalScalarField(frame, table, 6, sizeof(byte), context);
        ValidateOptionalStringField(frame, table, 8, context);
        ValidateOptionalStringField(frame, table, 10, context);
        ValidateOptionalScalarField(frame, table, 12, sizeof(int), context);
        ValidateOptionalScalarField(frame, table, 14, sizeof(int), context);
        ValidateOptionalScalarField(frame, table, 16, sizeof(int), context);
        ValidateOptionalScalarField(frame, table, 18, sizeof(byte), context);
        ValidateOptionalScalarField(frame, table, 20, sizeof(byte), context);
        ValidateOptionalScalarField(frame, table, 22, sizeof(byte), context);
        ValidateOptionalStringField(frame, table, 24, context);
    }

    private static void ValidateFeatureFrame(ReadOnlySpan<byte> frame, FeatureBounds bounds, ulong featureNumber)
    {
        var context = $"feature {featureNumber:N0}";
        var table = ReadRootTable(frame, context);
        if (TryReadIndirectTable(frame, table, 4, $"{context}.geometry", out var geometryTable))
        {
            Span<int> ancestors = stackalloc int[MaxGeometryNestingDepth];
            var tracker = new GeometryBudgetTracker(bounds.MaxVertices, bounds.MaxRings);
            ValidateGeometryTable(frame, geometryTable, depth: 0, ancestors, ref tracker, context);
        }

        ValidateOptionalVectorField(frame, table, 6, sizeof(byte), frame.Length, $"{context}.properties");
        ValidateOptionalColumnVector(frame, table, 8, $"{context}.columns");
    }

    private static void ValidateGeometryTable(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int depth,
        Span<int> ancestors,
        ref GeometryBudgetTracker tracker,
        string context)
    {
        if (depth >= MaxGeometryNestingDepth)
        {
            throw new InvalidDataException(
                $"The FlatGeobuf {context} geometry nesting depth exceeds the maximum of {MaxGeometryNestingDepth}.");
        }

        for (var i = 0; i < depth; i++)
        {
            if (ancestors[i] == table.Position)
            {
                throw new InvalidDataException(
                    $"The FlatGeobuf {context} geometry contains a cyclic part reference.");
            }
        }

        tracker.ConsumeGeometryNode(context);
        ancestors[depth] = table.Position;

        if (TryReadVector(frame, table, 4, sizeof(uint), tracker.MaxRings, $"{context}.geometry.ends", out var endsLen, out var endsStart))
        {
            tracker.ConsumeRings(endsLen, context);
        }

        var maxXyElements = tracker.MaxVertices <= int.MaxValue / 2 ? tracker.MaxVertices * 2 : int.MaxValue;
        if (TryReadVector(frame, table, 6, sizeof(double), maxXyElements, $"{context}.geometry.xy", out var xyLen, out _))
        {
            if ((xyLen & 1) != 0)
            {
                throw new InvalidDataException($"The FlatGeobuf {context} geometry has an odd number of XY ordinates.");
            }

            tracker.ConsumeVertices(xyLen / 2, context);
        }

        ValidateRingEnds(frame.Slice(endsStart, endsLen * sizeof(uint)), xyLen / 2, context);

        ValidateOptionalVectorField(frame, table, 8, sizeof(double), tracker.MaxVertices, $"{context}.geometry.z");
        ValidateOptionalVectorField(frame, table, 10, sizeof(double), tracker.MaxVertices, $"{context}.geometry.m");
        ValidateOptionalVectorField(frame, table, 12, sizeof(double), tracker.MaxVertices, $"{context}.geometry.t");
        ValidateOptionalVectorField(frame, table, 14, sizeof(ulong), tracker.MaxVertices, $"{context}.geometry.tm");
        ValidateOptionalScalarField(frame, table, 16, sizeof(byte), $"{context}.geometry.type");

        if (TryReadVector(frame, table, 18, sizeof(uint), tracker.MaxRings, $"{context}.geometry.parts", out var partsLen, out var partsDataStart))
        {
            for (var i = 0; i < partsLen; i++)
            {
                var elemFieldPos = partsDataStart + (i * sizeof(uint));
                var partTable = ReadIndirectTableAt(frame, elemFieldPos, $"{context}.geometry.parts[{i}]");
                ValidateGeometryTable(frame, partTable, depth + 1, ancestors, ref tracker, context);
            }
        }
    }

    // Each entry is the vertex index after its ring or line. An empty one repeats the previous index.
    private static void ValidateRingEnds(ReadOnlySpan<byte> ends, int vertexCount, string context)
    {
        uint previous = 0;
        for (; !ends.IsEmpty; ends = ends[sizeof(uint)..])
        {
            var end = BinaryPrimitives.ReadUInt32LittleEndian(ends);
            if (end < previous || end > vertexCount)
            {
                throw new InvalidDataException($"The FlatGeobuf {context} geometry has a ring that ends outside its vertices.");
            }

            previous = end;
        }
    }

    private static void ValidateOptionalColumnVector(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int vtableSlot,
        string context)
    {
        if (!TryReadVector(frame, table, vtableSlot, sizeof(uint), MaxColumns, context, out var count, out var dataStart))
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var elemFieldPos = dataStart + (i * sizeof(uint));
            var columnTable = ReadIndirectTableAt(frame, elemFieldPos, context);
            ValidateColumnTable(frame, columnTable, context);
        }
    }

    private static FlatBufferTable ReadRootTable(ReadOnlySpan<byte> frame, string context)
    {
        if (frame.Length < sizeof(uint))
        {
            throw new InvalidDataException($"The FlatGeobuf {context} frame is too small to contain a root table.");
        }

        var rootPos = BinaryPrimitives.ReadUInt32LittleEndian(frame);
        if (rootPos < sizeof(uint) || rootPos > (uint)(frame.Length - sizeof(int)))
        {
            throw new InvalidDataException($"The FlatGeobuf {context} root table offset is out of bounds.");
        }

        return ReadTableAt(frame, (int)rootPos, context);
    }

    private static FlatBufferTable ReadTableAt(ReadOnlySpan<byte> frame, int tablePos, string context)
    {
        if (tablePos < sizeof(uint) || tablePos > frame.Length - sizeof(int))
        {
            throw new InvalidDataException($"The FlatGeobuf {context} table offset is out of bounds.");
        }

        var vtableRel = BinaryPrimitives.ReadInt32LittleEndian(frame[tablePos..]);
        var vtablePosLong = (long)tablePos - vtableRel;
        if (vtablePosLong < 0 || vtablePosLong > frame.Length - (2 * sizeof(ushort)))
        {
            throw new InvalidDataException($"The FlatGeobuf {context} vtable offset is out of bounds.");
        }

        var vtablePos = (int)vtablePosLong;
        var vtableLen = BinaryPrimitives.ReadUInt16LittleEndian(frame[vtablePos..]);
        var tableLen = BinaryPrimitives.ReadUInt16LittleEndian(frame[(vtablePos + sizeof(ushort))..]);
        if (vtableLen < 2 * sizeof(ushort) || (vtableLen & 1) != 0 || vtablePos + vtableLen > frame.Length)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} vtable length is invalid.");
        }

        if (tableLen < sizeof(int) || tablePos + tableLen > frame.Length)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} table length is invalid.");
        }

        return new FlatBufferTable(tablePos, tableLen, vtablePos, vtableLen);
    }

    private static bool TryReadFieldPosition(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int vtableSlot,
        int fieldSize,
        string context,
        out int fieldPos)
    {
        if (vtableSlot + sizeof(ushort) > table.VTableLength)
        {
            fieldPos = 0;
            return false;
        }

        var fieldOffset = BinaryPrimitives.ReadUInt16LittleEndian(frame[(table.VTablePosition + vtableSlot)..]);
        if (fieldOffset == 0)
        {
            fieldPos = 0;
            return false;
        }

        if (fieldOffset < sizeof(int) || fieldOffset + fieldSize > table.TableLength)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} field offset is out of bounds.");
        }

        fieldPos = table.Position + fieldOffset;
        if (fieldPos + fieldSize > frame.Length)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} field extends past the frame.");
        }

        return true;
    }

    private static void ValidateOptionalScalarField(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int vtableSlot,
        int fieldSize,
        string context)
    {
        _ = TryReadFieldPosition(frame, table, vtableSlot, fieldSize, context, out _);
    }

    private static void ValidateOptionalStringField(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int vtableSlot,
        string context)
    {
        _ = TryReadVector(frame, table, vtableSlot, sizeof(byte), frame.Length, context, out _, out _);
    }

    private static void ValidateOptionalVectorField(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int vtableSlot,
        int elementSize,
        int maxElements,
        string context)
    {
        _ = TryReadVector(frame, table, vtableSlot, elementSize, maxElements, context, out _, out _);
    }

    private static bool TryReadVector(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int vtableSlot,
        int elementSize,
        int maxElements,
        string context,
        out int length,
        out int dataStart)
    {
        if (!TryReadFieldPosition(frame, table, vtableSlot, sizeof(uint), context, out var fieldPos))
        {
            length = 0;
            dataStart = 0;
            return false;
        }

        var rel = BinaryPrimitives.ReadInt32LittleEndian(frame[fieldPos..]);
        if (rel <= 0)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} vector offset is invalid.");
        }

        var vectorPosLong = (long)fieldPos + rel;
        if (vectorPosLong > frame.Length - sizeof(int))
        {
            throw new InvalidDataException($"The FlatGeobuf {context} vector offset is out of bounds.");
        }

        var vectorPos = (int)vectorPosLong;
        length = BinaryPrimitives.ReadInt32LittleEndian(frame[vectorPos..]);
        if (length < 0)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} vector length is negative.");
        }

        var dataStartLong = (long)vectorPos + sizeof(int);
        var byteLength = (long)length * elementSize;
        if (dataStartLong + byteLength > frame.Length)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} vector extends past the frame.");
        }

        if (length > maxElements)
        {
            throw new InvalidDataException(
                $"The FlatGeobuf {context} vector length ({length:N0}) exceeds the maximum allowed ({maxElements:N0}).");
        }

        dataStart = (int)dataStartLong;
        return true;
    }

    private static bool TryReadIndirectTable(
        ReadOnlySpan<byte> frame,
        FlatBufferTable table,
        int vtableSlot,
        string context,
        out FlatBufferTable target)
    {
        if (!TryReadFieldPosition(frame, table, vtableSlot, sizeof(uint), context, out var fieldPos))
        {
            target = default;
            return false;
        }

        target = ReadIndirectTableAt(frame, fieldPos, context);
        return true;
    }

    private static FlatBufferTable ReadIndirectTableAt(ReadOnlySpan<byte> frame, int fieldPos, string context)
    {
        var rel = BinaryPrimitives.ReadInt32LittleEndian(frame[fieldPos..]);
        if (rel <= 0)
        {
            throw new InvalidDataException($"The FlatGeobuf {context} table offset is invalid.");
        }

        var targetPosLong = (long)fieldPos + rel;
        if (targetPosLong < sizeof(uint) || targetPosLong > frame.Length - sizeof(int))
        {
            throw new InvalidDataException($"The FlatGeobuf {context} table offset is out of bounds.");
        }

        return ReadTableAt(frame, (int)targetPosLong, context);
    }

    private readonly record struct DeclaredHeader(uint HeaderSize, ulong FeatureCount, ushort IndexNodeSize);

    private readonly record struct FeatureBounds(int MaxVertices, int MaxRings, long MaxFrameBytes);

    private readonly record struct FlatBufferTable(int Position, int TableLength, int VTablePosition, int VTableLength);

    private struct GeometryBudgetTracker(int maxVertices, int maxRings)
    {
        private readonly int _maxNodes = maxRings < int.MaxValue ? maxRings + 1 : int.MaxValue;
        private int _vertices;
        private int _rings;
        private int _nodes;

        public readonly int MaxVertices => maxVertices;

        public readonly int MaxRings => maxRings;

        public void ConsumeGeometryNode(string context)
        {
            if (++_nodes > _maxNodes)
            {
                throw new InvalidDataException(
                    $"The FlatGeobuf {context} geometry part count exceeds the maximum allowed ({maxRings:N0}).");
            }
        }

        public void ConsumeVertices(int count, string context)
        {
            if (count > maxVertices - _vertices)
            {
                throw new InvalidDataException(
                    $"The FlatGeobuf {context} geometry vertex count exceeds the maximum allowed ({maxVertices:N0}).");
            }

            _vertices += count;
        }

        public void ConsumeRings(int count, string context)
        {
            if (count > maxRings - _rings)
            {
                throw new InvalidDataException(
                    $"The FlatGeobuf {context} geometry ring count exceeds the maximum allowed ({maxRings:N0}).");
            }

            _rings += count;
        }
    }
}
