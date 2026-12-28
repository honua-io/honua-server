// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Core.Features.Scene.PointCloud;

public sealed record CopcSourceMetadata
{
    public required LasHeader Header { get; init; }
    public required string CoordinateSystemWkt { get; init; }
    public required ulong RootHierarchyOffset { get; init; }
    public required ulong RootHierarchySize { get; init; }
}

public static class CopcSourceMetadataReader
{
    private const int Las14HeaderSize = 375;
    private const int VlrHeaderSize = 54;
    private const int EvlrHeaderSize = 60;
    private const int CopcInfoSize = 160;
    private const int FirstProbeSize = Las14HeaderSize + VlrHeaderSize + CopcInfoSize;
    private const int MaxRecords = 4096;
    private const int MaxWktBytes = 256 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly record struct SourceAccess(
        Func<long, int, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> ReadRange,
        long ObjectLength);

    private readonly record struct ByteRange(long Offset, int Length);

    private readonly record struct CopcByteSpan(ulong Offset, ulong Length);

    private sealed class ScanContext
    {
        public required ReadOnlyMemory<byte> Probe { get; init; }
        public required LasHeader Header { get; init; }
        public required byte[] FirstVlr { get; init; }
        public required CopcByteSpan Root { get; init; }
        public bool HasLaszip { get; set; }
        public bool HierarchyContainsRoot { get; set; }
        public string? Wkt { get; set; }
    }

    public static async ValueTask<CopcSourceMetadata> ReadAsync(
        Func<long, int, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> readRange,
        long objectLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readRange);
        if (objectLength < FirstProbeSize)
        {
            throw Invalid("COPC source is shorter than its required header and info record.");
        }

        var access = new SourceAccess(readRange, objectLength);
        var probe = await ReadExactAsync(access, new ByteRange(0, FirstProbeSize), cancellationToken);
        var header = ParseAndValidatePublicHeader(probe.Span, objectLength);
        var firstVlr = probe.Slice(Las14HeaderSize, VlrHeaderSize).ToArray();
        var root = ParseCopcInfo(probe.Span, firstVlr, objectLength);
        var context = new ScanContext
        {
            Probe = probe,
            Header = header,
            FirstVlr = firstVlr,
            Root = root
        };

        await ScanVlrsAsync(access, context, cancellationToken);
        await ScanEvlrsAsync(access, context, cancellationToken);

        if (!context.HasLaszip || !context.HierarchyContainsRoot || string.IsNullOrWhiteSpace(context.Wkt))
        {
            throw Invalid("COPC requires LASzip, WKT, and a hierarchy record containing its root page.");
        }

        return new CopcSourceMetadata
        {
            Header = header,
            CoordinateSystemWkt = context.Wkt,
            RootHierarchyOffset = root.Offset,
            RootHierarchySize = root.Length
        };
    }

    private static LasHeader ParseAndValidatePublicHeader(ReadOnlySpan<byte> probe, long objectLength)
    {
        var header = LasPointCloudReader.ReadSourceHeader(probe[..Las14HeaderSize]);
        if (header.VersionMajor != 1 || header.VersionMinor != 4 || header.HeaderSize != Las14HeaderSize ||
            header.PointDataRecordFormat is not (6 or 7 or 8) ||
            (probe[104] & 0xC0) == 0 ||
            (BinaryPrimitives.ReadUInt16LittleEndian(probe.Slice(6, 2)) & 0x10) == 0)
        {
            throw Invalid("COPC requires compressed LAS 1.4 point format 6, 7, or 8 with WKT CRS.");
        }

        if (!ValidBounds(header) || header.OffsetToPointData > objectLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(probe.Slice(100, 4)) is < 1 or > MaxRecords)
        {
            throw Invalid("COPC public header has invalid bounds, offsets, or VLR count.");
        }

        return header;
    }

    private static CopcByteSpan ParseCopcInfo(ReadOnlySpan<byte> probe, byte[] firstVlr, long objectLength)
    {
        if (!HasIdentity(firstVlr, "copc", 1) ||
            BinaryPrimitives.ReadUInt16LittleEndian(firstVlr.AsSpan(20, 2)) != CopcInfoSize ||
            BinaryPrimitives.ReadUInt16LittleEndian(firstVlr.AsSpan(0, 2)) != 0)
        {
            throw Invalid("The required 160-byte COPC info VLR must start at offset 375.");
        }

        var info = probe.Slice(Las14HeaderSize + VlrHeaderSize, CopcInfoSize);
        var root = new CopcByteSpan(
            BinaryPrimitives.ReadUInt64LittleEndian(info.Slice(40, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(info.Slice(48, 8)));
        if (!ValidFinite(info) || root.Length < 32 || root.Length % 32 != 0 ||
            !WithinObject(root, objectLength) ||
            info.Slice(72, 88).IndexOfAnyExcept((byte)0) >= 0)
        {
            throw Invalid("COPC info VLR has invalid geometry, hierarchy range, or reserved fields.");
        }

        return root;
    }

    private static async ValueTask ScanVlrsAsync(
        SourceAccess access,
        ScanContext context,
        CancellationToken cancellationToken)
    {
        var vlrCount = BinaryPrimitives.ReadUInt32LittleEndian(context.Probe.Span.Slice(100, 4));
        var vlrOffset = (long)Las14HeaderSize;
        for (var i = 0; i < vlrCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = i == 0
                ? context.FirstVlr
                : (await ReadExactAsync(access, new ByteRange(vlrOffset, VlrHeaderSize), cancellationToken)).ToArray();
            var payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(20, 2));
            var payloadOffset = checked(vlrOffset + VlrHeaderSize);
            var next = checked(payloadOffset + payloadLength);
            if (next > context.Header.OffsetToPointData || next > access.ObjectLength)
            {
                throw Invalid("A COPC VLR extends beyond the point-data offset or source object.");
            }

            await ProcessVlrAsync(access, (record, new ByteRange(payloadOffset, payloadLength), context), cancellationToken);
            vlrOffset = next;
        }
    }

    private static async ValueTask ProcessVlrAsync(
        SourceAccess access,
        (byte[] Record, ByteRange Payload, ScanContext Context) entry,
        CancellationToken cancellationToken)
    {
        if (HasIdentity(entry.Record, "laszip encoded", 22204))
        {
            if (entry.Payload.Length < 40)
            {
                throw Invalid("COPC LASzip record is too short.");
            }

            var laszipHeader = await ReadExactAsync(access, new ByteRange(entry.Payload.Offset, 34), cancellationToken);
            var itemCount = BinaryPrimitives.ReadUInt16LittleEndian(laszipHeader.Span.Slice(32, 2));
            if (itemCount == 0 || 34 + 6 * itemCount != entry.Payload.Length)
            {
                throw Invalid("COPC LASzip item layout is invalid.");
            }

            entry.Context.HasLaszip = true;
        }
        else if (HasIdentity(entry.Record, "LASF_Projection", 2112))
        {
            entry.Context.Wkt = await ReadWktAsync(access, entry.Payload, cancellationToken);
        }
        else if (HasIdentity(entry.Record, "copc", 1000))
        {
            var payload = new CopcByteSpan((ulong)entry.Payload.Offset, (ulong)entry.Payload.Length);
            entry.Context.HierarchyContainsRoot |= ContainsRoot(payload, entry.Context.Root);
        }
    }

    private static async ValueTask ScanEvlrsAsync(
        SourceAccess access,
        ScanContext context,
        CancellationToken cancellationToken)
    {
        var evlrOffset = BinaryPrimitives.ReadUInt64LittleEndian(context.Probe.Span.Slice(235, 8));
        var evlrCount = BinaryPrimitives.ReadUInt32LittleEndian(context.Probe.Span.Slice(243, 4));
        if (evlrCount > MaxRecords || (evlrCount == 0) != (evlrOffset == 0) ||
            (evlrCount > 0 && (evlrOffset < context.Header.OffsetToPointData || evlrOffset > (ulong)access.ObjectLength)))
        {
            throw Invalid("COPC extended VLR offset or count is invalid.");
        }

        for (var i = 0; i < evlrCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (evlrOffset > long.MaxValue)
            {
                throw Invalid("COPC extended VLR offset exceeds supported file offsets.");
            }

            var record = await ReadExactAsync(access, new ByteRange((long)evlrOffset, EvlrHeaderSize), cancellationToken);
            var payloadLength = BinaryPrimitives.ReadUInt64LittleEndian(record.Span.Slice(20, 8));
            var payload = new CopcByteSpan(evlrOffset + EvlrHeaderSize, payloadLength);
            if (!WithinObject(payload, access.ObjectLength))
            {
                throw Invalid("A COPC extended VLR extends beyond the source object.");
            }

            await ProcessEvlrAsync(access, (record, payload, context), cancellationToken);
            evlrOffset = payload.Offset + payload.Length;
        }
    }

    private static async ValueTask ProcessEvlrAsync(
        SourceAccess access,
        (ReadOnlyMemory<byte> Record, CopcByteSpan Payload, ScanContext Context) entry,
        CancellationToken cancellationToken)
    {
        if (HasIdentity(entry.Record.Span, "copc", 1000))
        {
            entry.Context.HierarchyContainsRoot |= ContainsRoot(entry.Payload, entry.Context.Root);
        }
        else if (HasIdentity(entry.Record.Span, "LASF_Projection", 2112))
        {
            if (entry.Payload.Length > MaxWktBytes)
            {
                throw Invalid("COPC WKT record exceeds the metadata budget.");
            }

            entry.Context.Wkt = await ReadWktAsync(
                access,
                new ByteRange((long)entry.Payload.Offset, (int)entry.Payload.Length),
                cancellationToken);
        }
    }

    private static bool HasIdentity(ReadOnlySpan<byte> record, string userId, ushort recordId)
    {
        var encoded = Encoding.ASCII.GetBytes(userId);
        var field = record.Slice(2, 16);
        return BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(18, 2)) == recordId &&
            field[..encoded.Length].SequenceEqual(encoded) &&
            field[encoded.Length..].IndexOfAnyExcept((byte)0) < 0;
    }

    private static bool ValidBounds(LasHeader header)
        => double.IsFinite(header.ScaleX) && header.ScaleX > 0 &&
           double.IsFinite(header.ScaleY) && header.ScaleY > 0 &&
           double.IsFinite(header.ScaleZ) && header.ScaleZ > 0 &&
           double.IsFinite(header.OffsetXValue) && double.IsFinite(header.OffsetYValue) &&
           double.IsFinite(header.OffsetZValue) &&
           double.IsFinite(header.MinX) && double.IsFinite(header.MaxX) && header.MinX <= header.MaxX &&
           double.IsFinite(header.MinY) && double.IsFinite(header.MaxY) && header.MinY <= header.MaxY &&
           double.IsFinite(header.MinZ) && double.IsFinite(header.MaxZ) && header.MinZ <= header.MaxZ;

    private static bool ValidFinite(ReadOnlySpan<byte> info)
    {
        for (var offset = 0; offset < 40; offset += 8)
        {
            var value = BinaryPrimitives.ReadDoubleLittleEndian(info.Slice(offset, 8));
            if (!double.IsFinite(value) || ((offset is 24 or 32) && value <= 0))
            {
                return false;
            }
        }

        var minTime = BinaryPrimitives.ReadDoubleLittleEndian(info.Slice(56, 8));
        var maxTime = BinaryPrimitives.ReadDoubleLittleEndian(info.Slice(64, 8));
        return double.IsFinite(minTime) && double.IsFinite(maxTime) && minTime <= maxTime;
    }

    private static bool WithinObject(CopcByteSpan span, long objectLength)
        => span.Offset <= (ulong)objectLength && span.Length <= (ulong)objectLength - span.Offset;

    private static bool ContainsRoot(CopcByteSpan payload, CopcByteSpan root)
        => root.Offset >= payload.Offset && root.Length <= payload.Length &&
           root.Offset - payload.Offset <= payload.Length - root.Length;

    private static async ValueTask<string> ReadWktAsync(
        SourceAccess access,
        ByteRange range,
        CancellationToken cancellationToken)
    {
        if (range.Length is < 2 or > MaxWktBytes)
        {
            throw Invalid("COPC WKT record is missing or exceeds the metadata budget.");
        }

        var payload = await ReadExactAsync(access, range, cancellationToken);
        var span = payload.Span;
        // PDAL writers.copc omits the trailing NUL on record 2112; reject embedded NULs and empty text.
        var wktBytes = span[^1] == 0 ? span[..^1] : span;
        if (wktBytes.IsEmpty || wktBytes.IndexOf((byte)0) >= 0)
        {
            throw Invalid("COPC WKT record must be a non-empty string without embedded NUL bytes.");
        }

        try
        {
            return StrictUtf8.GetString(wktBytes);
        }
        catch (DecoderFallbackException)
        {
            throw Invalid("COPC WKT record is not valid UTF-8.");
        }
    }

    private static async ValueTask<ReadOnlyMemory<byte>> ReadExactAsync(
        SourceAccess access,
        ByteRange range,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (range.Offset < 0 || range.Length < 0 || range.Offset > access.ObjectLength || range.Length > access.ObjectLength - range.Offset)
        {
            throw Invalid("COPC metadata range extends beyond the source object.");
        }

        var result = await access.ReadRange(range.Offset, range.Length, cancellationToken);
        if (result.Length != range.Length)
        {
            throw Invalid("COPC metadata range read was truncated.");
        }

        return result;
    }

    private static LasFormatException Invalid(string message)
        => new(SceneGenerationErrorCodes.ModelAssetInvalid, message);
}
