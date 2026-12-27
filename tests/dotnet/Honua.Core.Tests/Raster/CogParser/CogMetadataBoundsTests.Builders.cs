// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using NSubstitute;

namespace Honua.Core.Tests.Raster.CogParser;

public sealed partial class CogMetadataBoundsTests
{
    private const long BigTiffIfdStride = 2_000_000L;

    private static TagSpec Tag(ushort tag, ushort type, (uint Count, uint Value) payload)
        => new() { Tag = tag, Type = type, Count = payload.Count, ValueOrOffset = payload.Value };

    private static TagSpec[] BuildHugeTileIndexTags(HugeTileIndexSpec spec)
        =>
        [
            Tag(256, 4, (1, spec.Dimension)),
            Tag(257, 4, (1, spec.Dimension)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (spec.TileCount, spec.OffsetsAt)),
            Tag(325, 4, (spec.TileCount, spec.CountsAt)),
        ];

    private static byte[] BuildPlanarCog(uint tileCount)
    {
        const uint offsetsAt = 200;
        var countsAt = offsetsAt + (tileCount * 4);
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 512)),
            Tag(257, 4, (1, 512)),
            Tag(259, 3, (1, 1)),
            Tag(277, 3, (1, 3)),
            Tag(284, 3, (1, 2)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (tileCount, offsetsAt)),
            Tag(325, 4, (tileCount, countsAt)),
        ]);
        var result = new byte[countsAt + (tileCount * 4)];
        Buffer.BlockCopy(tiff, 0, result, 0, tiff.Length);
        for (var i = 0; i < tileCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan((int)offsetsAt + (i * 4)), (uint)(4096 + (i * 1024)));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan((int)countsAt + (i * 4)), 1024u);
        }

        return result;
    }

    private static byte[] BuildSingleIfdClassicTiff(TagSpec[] tags)
        => BuildMultiIfdClassicTiff([(8u, 0u, tags)]);

    private static byte[] BuildMultiIfdClassicTiff(IReadOnlyList<(uint Offset, uint NextOffset, TagSpec[] Tags)> ifds)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0x4949);
        writer.Write((ushort)42);
        writer.Write(ifds[0].Offset);

        foreach (var (offset, nextOffset, tags) in ifds)
        {
            stream.Position = offset;
            writer.Write((ushort)tags.Length);
            foreach (var tag in tags)
            {
                writer.Write(tag.Tag);
                writer.Write(tag.Type);
                writer.Write(tag.Count);
                writer.Write(tag.ValueOrOffset);
            }

            writer.Write(nextOffset);
        }

        return stream.ToArray();
    }

    private static (ICloudRangeReader Reader, ReadProbe Probe) CreateTrackingReader(byte[] data)
    {
        var probe = new ReadProbe();
        var reader = CreateRangeReader(data.Length, (offset, length) =>
        {
            probe.Record(offset, length);
            var available = Math.Max(0, data.Length - (int)offset);
            var bytesToRead = Math.Min(length, available);
            var result = new byte[bytesToRead];
            if (bytesToRead > 0)
            {
                Buffer.BlockCopy(data, (int)offset, result, 0, bytesToRead);
            }

            return result;
        });
        return (reader, probe);
    }

    private static (ICloudRangeReader Reader, ReadProbe Probe) CreateSyntheticZeroTailReader(byte[] headerPrefix)
    {
        var probe = new ReadProbe();
        var reader = CreateRangeReader(100_000_000L, (offset, length) =>
        {
            probe.Record(offset, length);
            var result = new byte[length];
            if (offset < headerPrefix.Length)
            {
                var copyLength = Math.Min(length, headerPrefix.Length - (int)offset);
                Buffer.BlockCopy(headerPrefix, (int)offset, result, 0, copyLength);
            }

            return result;
        });
        return (reader, probe);
    }

    private static (ICloudRangeReader Reader, ReadProbe Probe) CreateOversizedIfdChainReader(int ifdCount, int entriesPerIfd)
    {
        var probe = new ReadProbe();
        var reader = CreateRangeReader((ifdCount + 2) * BigTiffIfdStride, (offset, length) =>
        {
            probe.Record(offset, length);
            var buffer = new byte[length];
            if (offset == 0 && length >= 16)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), 0x4949);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), 43);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), 8);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 0);
                BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8, 8), BigTiffIfdStride);
                return buffer;
            }

            var ifdIndex = (int)((offset / BigTiffIfdStride) - 1);
            if (offset % BigTiffIfdStride == 0 && ifdIndex >= 0 && ifdIndex < ifdCount)
            {
                WriteBigTiffIfdSlice(buffer, ifdIndex, (ifdCount, entriesPerIfd));
            }

            return buffer;
        });
        return (reader, probe);
    }

    private static ICloudRangeReader CreateRangeReader(long objectSize, Func<long, int, byte[]> readSlice)
    {
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectSizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(objectSize);
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => readSlice(call.ArgAt<long>(2), call.ArgAt<int>(3)));
        return reader;
    }

    private static void WriteBigTiffIfdSlice(byte[] buffer, int ifdIndex, (int IfdCount, int EntriesPerIfd) chain)
    {
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(0, 8), chain.EntriesPerIfd);
        WriteBigTiffEntry(buffer, 8 + (0 * 20), new BigTiffTagSpec { Tag = 256, Type = 4, Count = 1, ValueOrOffset = 256 });
        WriteBigTiffEntry(buffer, 8 + (1 * 20), new BigTiffTagSpec { Tag = 257, Type = 4, Count = 1, ValueOrOffset = 256 });
        WriteBigTiffEntry(buffer, 8 + (2 * 20), new BigTiffTagSpec { Tag = 259, Type = 3, Count = 1, ValueOrOffset = 1 });
        WriteBigTiffEntry(buffer, 8 + (3 * 20), new BigTiffTagSpec { Tag = 322, Type = 4, Count = 1, ValueOrOffset = 256 });
        WriteBigTiffEntry(buffer, 8 + (4 * 20), new BigTiffTagSpec { Tag = 323, Type = 4, Count = 1, ValueOrOffset = 256 });
        WriteBigTiffEntry(buffer, 8 + (5 * 20), new BigTiffTagSpec { Tag = 324, Type = 4, Count = 1, ValueOrOffset = 5000 });
        WriteBigTiffEntry(buffer, 8 + (6 * 20), new BigTiffTagSpec { Tag = 325, Type = 4, Count = 1, ValueOrOffset = 1000 });

        var nextPointerOffset = 8 + (chain.EntriesPerIfd * 20);
        if (buffer.Length >= nextPointerOffset + 8 && ifdIndex + 1 < chain.IfdCount)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(nextPointerOffset, 8), (ifdIndex + 2) * BigTiffIfdStride);
        }
    }

    private static void WriteBigTiffEntry(byte[] buffer, int pos, BigTiffTagSpec entry)
    {
        if (pos + 20 > buffer.Length)
        {
            return;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(pos, 2), entry.Tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(pos + 2, 2), entry.Type);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(pos + 4, 8), entry.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(pos + 12, 8), entry.ValueOrOffset);
    }

    private readonly record struct TagSpec
    {
        public required ushort Tag { get; init; }

        public required ushort Type { get; init; }

        public required uint Count { get; init; }

        public required uint ValueOrOffset { get; init; }
    }

    private readonly record struct BigTiffTagSpec
    {
        public required ushort Tag { get; init; }

        public required ushort Type { get; init; }

        public required ulong Count { get; init; }

        public required ulong ValueOrOffset { get; init; }
    }

    private readonly record struct HugeTileIndexSpec
    {
        public required uint Dimension { get; init; }

        public required uint TileCount { get; init; }

        public required uint OffsetsAt { get; init; }

        public required uint CountsAt { get; init; }
    }

    private sealed class ReadProbe
    {
        public int ReadCount { get; private set; }

        public long TotalBytesRequested { get; private set; }

        public List<(long Offset, int Length)> RemoteRequests { get; } = [];

        public void Record(long offset, int length)
        {
            ReadCount++;
            TotalBytesRequested += length;
            RemoteRequests.Add((offset, length));
        }
    }
}
