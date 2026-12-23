// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed class FileGdbRowIndexTests
{
    private const int RowsPerBlock = 1024;
    private const int LeadingOmittedBlocks = 20;
    private const int FirstShiftedObjectId = LeadingOmittedBlocks * RowsPerBlock;

    [UnitTest]
    public void ReadRows_FixtureWithOmittedBlocks_KeepsEachRowsObjectId()
    {
        using var gdb = GdbCopy.Open("sparse.gdb");
        using var reader = GdbTableReader.Open(gdb.TablePath(9));
        var objectIdField = reader.Fields.Single(field => field.FieldType == GdbFieldType.ObjectId).Name;
        var storedIdField = reader.Fields.Single(field => field.FieldType == GdbFieldType.Int32).Name;

        var rows = reader.ReadRows().ToList();

        rows.Select(row => row[objectIdField]).Should().Equal(2, 3, 4, 7, 8, 9, 10, 2049, 8191, 16384, 10000000, 10000001);
        rows.Should().OnlyContain(row => Equals(row[objectIdField], row[storedIdField]));
        reader.RowCount.Should().Be(rows.Count);
    }

    [UnitTheory]
    [InlineData(0x9, 123456)]
    [InlineData(0xa, 123456)]
    [InlineData(0xb, 1234567)]
    public void ReadRows_Version4FixtureWithOmittedBlocks_KeepsTheRowsObjectId(int fileNumber, int expectedObjectId)
    {
        using var gdb = GdbCopy.Open("with_holes_8.gdb");
        using var reader = GdbTableReader.Open(gdb.TablePath(fileNumber));
        var objectIdField = reader.Fields.Single(field => field.FieldType == GdbFieldType.ObjectId).Name;

        reader.ReadRows().Should().ContainSingle().Which[objectIdField].Should().Be(expectedObjectId);
        reader.RowCount.Should().Be(1);
    }

    [UnitTheory]
    [InlineData(0xc)]
    [InlineData(0xd)]
    [InlineData(0xe)]
    [InlineData(0xf)]
    public void ReadRows_Version4FixtureWithUndocumentedBlockMap_IsRefused(int fileNumber)
    {
        using var gdb = GdbCopy.Open("with_holes_8.gdb");

        gdb.ReadingRowsOf(fileNumber).Should().Throw<InvalidDataException>().WithMessage("*OBJECTIDs cannot be determined*");
    }

    [UnitTheory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ReadLayerStreamingAsync_BlocksOmittedBeforeTheRows_KeepsEachRowsObjectId(int version)
    {
        using var gdb = GdbCopy.Open();
        var layer = gdb.PointLayer();
        var dense = await gdb.ReadObjectIdsAsync(layer);

        gdb.OmitBlocksBeforeTheRows(layer.FileNumber, version);
        var sparse = await gdb.ReadObjectIdsAsync(layer);

        dense.Should().NotBeEmpty();
        sparse.Should().Equal(dense.Select(objectId => objectId + FirstShiftedObjectId));
    }

    [UnitTest]
    public async Task ReadLayerStreamingAsync_Version4TableWithoutOmittedBlocks_ReadsEveryRow()
    {
        using var gdb = GdbCopy.Open();
        var layer = gdb.PointLayer();
        var version3 = await gdb.ReadObjectIdsAsync(layer);

        gdb.ConvertToDenseVersion4(layer.FileNumber);

        (await gdb.ReadObjectIdsAsync(layer)).Should().Equal(version3);
        gdb.PointLayer().RowCount.Should().Be(layer.RowCount);
    }

    [UnitTest]
    public void DiscoverLayers_CatalogWithOmittedBlocks_PairsTheNameWithItsOwnFile()
    {
        const int catalogFileNumber = 1;
        using var gdb = GdbCopy.Open();
        var shiftedFileNumber = gdb.PointLayer().FileNumber + FirstShiftedObjectId;
        gdb.RenumberTable(gdb.PointLayer().FileNumber, shiftedFileNumber);

        gdb.OmitBlocksBeforeTheRows(catalogFileNumber, version: 3);

        FileGdbReader.DiscoverLayers(gdb.Path).Should().ContainSingle()
            .Which.Should().Match<FileGdbReader.FileGdbLayerInfo>(layer =>
                layer.Name == "point" && layer.FileNumber == shiftedFileNumber);
    }

    [UnitTheory]
    [InlineData(0, 0)]
    [InlineData(0, int.MaxValue)]
    [InlineData(0, -1)]
    [InlineData(4, LeadingOmittedBlocks)]
    [InlineData(4, int.MaxValue)]
    [InlineData(4, -1)]
    [InlineData(8, 2)]
    [InlineData(16, 0)]
    [InlineData(16, 3)]
    public void ReadRows_Version3TrailerValueContradictsTheIndex_IsRefused(int trailerOffset, int value)
    {
        using var gdb = GdbCopy.Open();
        var fileNumber = gdb.PointLayer().FileNumber;
        gdb.OmitBlocksBeforeTheRows(fileNumber, version: 3);

        gdb.OverwriteTrailer(fileNumber, trailerOffset, value);

        gdb.ReadingRowsOf(fileNumber).Should().Throw<InvalidDataException>().WithMessage("*table index*");
    }

    [UnitTheory]
    [InlineData(0, FirstShiftedObjectId)]
    [InlineData(4, 1)]
    [InlineData(8, 0)]
    [InlineData(8, 32938)]
    [InlineData(8, -1)]
    [InlineData(12, 2)]
    [InlineData(34, 3)]
    [InlineData(12 + 22 + 32768, 4)]
    public void ReadRows_Version4BlockMapCannotBeDecoded_IsRefused(int trailerOffset, int value)
    {
        using var gdb = GdbCopy.Open();
        var fileNumber = gdb.PointLayer().FileNumber;
        gdb.OmitBlocksBeforeTheRows(fileNumber, version: 4);

        gdb.OverwriteTrailer(fileNumber, trailerOffset, value);

        gdb.ReadingRowsOf(fileNumber).Should().Throw<InvalidDataException>().WithMessage("*table index*");
    }

    [UnitTheory]
    [InlineData(3)]
    [InlineData(4)]
    public void ReadRows_IndexEndsInsideItsBlockMap_IsRefused(int version)
    {
        using var gdb = GdbCopy.Open();
        var fileNumber = gdb.PointLayer().FileNumber;
        gdb.OmitBlocksBeforeTheRows(fileNumber, version);

        gdb.TruncateIndexToTrailerLength(fileNumber, trailerLength: 17);

        gdb.ReadingRowsOf(fileNumber).Should().Throw<InvalidDataException>().WithMessage("*table index*");
    }

    [UnitTest]
    public void ReadRows_MissingIndexForTableWithRows_ThrowsInvalidDataException()
    {
        using var gdb = GdbCopy.Open();
        var fileNumber = gdb.PointLayer().FileNumber;
        gdb.DeleteIndex(fileNumber);

        gdb.ReadingRowsOf(fileNumber).Should().Throw<InvalidDataException>().WithMessage("*table index*");
    }

    [UnitTest]
    public void ReadRows_ShortIndexForTableWithRows_ThrowsInvalidDataException()
    {
        using var gdb = GdbCopy.Open();
        var fileNumber = gdb.PointLayer().FileNumber;
        gdb.TruncateIndexToLength(fileNumber, 8);

        gdb.ReadingRowsOf(fileNumber).Should().Throw<InvalidDataException>().WithMessage("*table index*");
    }

    [UnitTest]
    public void Discover_TableWithRowsAndMissingIndex_ReportsTableAsUnreadable()
        => AssertDiscoverReportsPointUnreadable(static (gdb, fileNumber) => gdb.DeleteIndex(fileNumber));

    [UnitTest]
    public void Discover_TableWithRowsAndShortIndex_ReportsTableAsUnreadable()
        => AssertDiscoverReportsPointUnreadable(static (gdb, fileNumber) => gdb.TruncateIndexToLength(fileNumber, 8));

    private static void AssertDiscoverReportsPointUnreadable(Action<GdbCopy, int> corruptIndex)
    {
        using var gdb = GdbCopy.Open();
        var point = FileGdbReader.Discover(gdb.Path).Layers.Single(layer => layer.Name == "point");
        corruptIndex(gdb, point.FileNumber);

        var after = FileGdbReader.Discover(gdb.Path);

        after.Layers.Should().NotContain(layer => layer.Name == "point")
            .And.Contain(layer => layer.Name == "multipoint");
        after.UnreadableTables.Should().Contain("point");
        after.Warnings.Should().ContainSingle().Which.Should().Contain("point");
    }

    [UnitTest]
    public void Discover_TableWithRowsAndTruncatedBlockMapIndex_ReportsTableAsUnreadable()
        => AssertDiscoverReportsPointUnreadable(static (gdb, fileNumber) =>
        {
            gdb.OmitBlocksBeforeTheRows(fileNumber, version: 3);
            gdb.TruncateIndexToTrailerLength(fileNumber, trailerLength: 17);
        });

    [UnitTest]
    public Task ReadLayerStreamingAsync_TableWithRowsAndMissingIndex_ThrowsInvalidDataException()
        => AssertStreamingThrowsOnUnusableIndexAsync(static (gdb, fileNumber) => gdb.DeleteIndex(fileNumber));

    [UnitTest]
    public Task ReadLayerStreamingAsync_TableWithRowsAndShortIndex_ThrowsInvalidDataException()
        => AssertStreamingThrowsOnUnusableIndexAsync(static (gdb, fileNumber) => gdb.TruncateIndexToLength(fileNumber, 8));

    private static async Task AssertStreamingThrowsOnUnusableIndexAsync(Action<GdbCopy, int> corruptIndex)
    {
        using var gdb = GdbCopy.Open();
        var layer = gdb.PointLayer();
        corruptIndex(gdb, layer.FileNumber);

        var read = async () => await gdb.ReadObjectIdsAsync(layer);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*table index*");
    }

    private sealed class GdbCopy : IDisposable
    {
        private const int HeaderLength = 16;
        private const int BitmapWords = 32;
        private const int Version4BitmapBytes = 32768;
        private const int TotalBlocks = LeadingOmittedBlocks + 1;

        private readonly string _root;

        private GdbCopy(string root, string databaseName)
        {
            _root = root;
            Path = System.IO.Path.Join(root, databaseName);
        }

        public string Path { get; }

        public static GdbCopy Open(string databaseName = "testopenfilegdb.gdb")
        {
            var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), $"honua-gdb-index-{Guid.NewGuid():N}");
            ZipFile.ExtractToDirectory(
                System.IO.Path.Join(AppContext.BaseDirectory, "Features", "Import", "Fixtures", $"{databaseName}.zip"),
                root);
            return new GdbCopy(root, databaseName);
        }

        public string TablePath(int fileNumber) => System.IO.Path.Join(Path, $"a{fileNumber:x8}.gdbtable");

        public FileGdbReader.FileGdbLayerInfo PointLayer()
            => FileGdbReader.DiscoverLayers(Path).Single(layer => layer.Name == "point");

        public async Task<List<int>> ReadObjectIdsAsync(FileGdbReader.FileGdbLayerInfo layer)
        {
            var objectIds = new List<int>();
            await foreach (var feature in FileGdbReader.ReadLayerStreamingAsync(Path, layer, CancellationToken.None))
            {
                var name = feature.Attributes.GetNames().Single(name => name.Equals("OBJECTID", StringComparison.OrdinalIgnoreCase));
                objectIds.Add((int)feature.Attributes[name]);
            }

            return objectIds;
        }

        public Action ReadingRowsOf(int fileNumber) => () =>
        {
            using var reader = GdbTableReader.Open(TablePath(fileNumber));
            _ = reader.ReadRows().ToList();
        };

        public void RenumberTable(int fileNumber, int newFileNumber)
        {
            File.Move(TablePath(fileNumber), TablePath(newFileNumber));
            File.Move(IndexPath(fileNumber), IndexPath(newFileNumber));
        }

        public void OmitBlocksBeforeTheRows(int fileNumber, int version)
        {
            var index = File.ReadAllBytes(IndexPath(fileNumber));
            var highestObjectId = FirstShiftedObjectId + BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(8));
            if (version == 4)
            {
                ConvertTableHeaderToVersion4(fileNumber);
                WriteIndex(fileNumber, Version4Header(index), [.. Int64Bytes(highestObjectId), .. Version4BlockMap()]);
                return;
            }

            var bitmap = new byte[BitmapWords * sizeof(int)];
            bitmap[LeadingOmittedBlocks / 8] = 1 << (LeadingOmittedBlocks % 8);
            BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan(8), highestObjectId);
            WriteIndex(fileNumber, index[..TrailerOffset(index)], [.. Int32Bytes(BitmapWords, TotalBlocks, 1, 1), .. bitmap]);
        }

        public void ConvertToDenseVersion4(int fileNumber)
        {
            var index = File.ReadAllBytes(IndexPath(fileNumber));
            var highestObjectId = BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(8));
            ConvertTableHeaderToVersion4(fileNumber);
            WriteIndex(fileNumber, Version4Header(index), [.. Int64Bytes(highestObjectId), .. Int32Bytes(0), .. Int64Bytes(0)]);
        }

        public void OverwriteTrailer(int fileNumber, int trailerOffset, int value)
        {
            var index = File.ReadAllBytes(IndexPath(fileNumber));
            BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan(TrailerOffset(index) + trailerOffset), value);
            File.WriteAllBytes(IndexPath(fileNumber), index);
        }

        public void TruncateIndexToTrailerLength(int fileNumber, int trailerLength)
        {
            var index = File.ReadAllBytes(IndexPath(fileNumber));
            File.WriteAllBytes(IndexPath(fileNumber), index[..(TrailerOffset(index) + trailerLength)]);
        }

        public void DeleteIndex(int fileNumber) => File.Delete(IndexPath(fileNumber));

        public void TruncateIndexToLength(int fileNumber, int length)
        {
            var index = File.ReadAllBytes(IndexPath(fileNumber));
            File.WriteAllBytes(IndexPath(fileNumber), index[..length]);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private string IndexPath(int fileNumber) => System.IO.Path.ChangeExtension(TablePath(fileNumber), ".gdbtablx");

        private static int TrailerOffset(byte[] index)
            => HeaderLength + (RowsPerBlock * BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(12)));

        private void WriteIndex(int fileNumber, byte[] headerAndOffsets, byte[] trailer)
            => File.WriteAllBytes(IndexPath(fileNumber), [.. headerAndOffsets, .. trailer]);

        private static byte[] Version4Header(byte[] version3Index)
            => [.. Int32Bytes(4, 1, 0), .. version3Index[12..TrailerOffset(version3Index)]];

        private static byte[] Version4BlockMap()
        {
            byte[] leading = [1, 0, 1, 0, 0, 0, .. new byte[16]];
            var bitmap = new byte[Version4BitmapBytes];
            bitmap[LeadingOmittedBlocks / 8] = 1 << (LeadingOmittedBlocks % 8);
            byte[] trailing = [1, .. new byte[51]];
            byte[] section = [.. leading, .. bitmap, .. trailing];
            return [.. Int32Bytes(section.Length), .. section];
        }

        // Version 4 keeps a has-deleted-rows flag where version 3 keeps the row count, and an int64 row count at byte 16.
        private void ConvertTableHeaderToVersion4(int fileNumber)
        {
            var table = File.ReadAllBytes(TablePath(fileNumber));
            var rowCount = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(4));
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(0), 4);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(4), 0);
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(16), rowCount);
            File.WriteAllBytes(TablePath(fileNumber), table);
        }

        private static byte[] Int32Bytes(params int[] values) => [.. values.SelectMany(BitConverter.GetBytes)];

        private static byte[] Int64Bytes(long value) => BitConverter.GetBytes(value);
    }
}
