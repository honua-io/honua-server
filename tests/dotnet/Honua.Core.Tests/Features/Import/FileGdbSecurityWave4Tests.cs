// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Import;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
[SecurityTest]
public sealed class FileGdbSecurityWave4Tests
{
    [UnitTest]
    public void ReadRows_DuplicateRowOffsetsInGdbTablx_ThrowsInvalidDataException()
    {
        using var gdb = ExtractedGdbFixture.Open();
        var layer = FileGdbReader.DiscoverLayers(gdb.Path).Single(candidate => candidate.Name == "point");
        var indexPath = Path.Join(gdb.Path, $"a{layer.FileNumber:x8}.gdbtablx");
        var tablePath = Path.Join(gdb.Path, $"a{layer.FileNumber:x8}.gdbtable");

        var index = File.ReadAllBytes(indexPath);
        var entrySize = BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(12, 4));
        // Alias slot 2 to the exact same offset as slot 1.
        Array.Copy(index, 16, index, 16 + entrySize, entrySize);
        File.WriteAllBytes(indexPath, index);

        using var reader = GdbTableReader.Open(tablePath);
        var act = () => reader.ReadRows().ToList();

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*duplicate row offsets*");
    }

    [UnitTest]
    public void DiscoverLayers_CatalogAliasedRowOffsets_ThrowsInvalidDataException()
    {
        using var gdb = ExtractedGdbFixture.Open();
        var catalogIndexPath = Path.Join(gdb.Path, "a00000001.gdbtablx");
        var index = File.ReadAllBytes(catalogIndexPath);
        var entrySize = BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(12, 4));

        // Alias slot 10 to slot 1 so the catalog index contains duplicate offsets.
        Array.Copy(index, 16, index, 16 + (9 * entrySize), entrySize);
        File.WriteAllBytes(catalogIndexPath, index);

        var act = () => FileGdbReader.DiscoverLayers(gdb.Path);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*duplicate row offsets*");
    }

    [UnitTest]
    public void DiscoverLayers_CatalogExceedingMaxIndexEntries_ThrowsInvalidDataException()
    {
        using var gdb = ExtractedGdbFixture.Open();
        var catalogIndexPath = Path.Join(gdb.Path, "a00000001.gdbtablx");
        const int entrySize = 4;
        const int n1024Blocks = (FileGdbReader.MaxCatalogIndexEntries / 1024) + 2;
        var oversized = new byte[16 + (n1024Blocks * 1024 * entrySize)];
        BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(0, 4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(4, 4), n1024Blocks);
        BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(12, 4), entrySize);
        File.WriteAllBytes(catalogIndexPath, oversized);

        var act = () => FileGdbReader.DiscoverLayers(gdb.Path);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*exceeds the supported limit*");
    }

    [UnitTest]
    public void DiscoverLayers_CancelledToken_ThrowsOperationCanceledException()
    {
        using var gdb = ExtractedGdbFixture.Open();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => FileGdbReader.DiscoverLayers(gdb.Path, cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void ReadRows_OverlappingRowOffsetsExceedingTableLength_ThrowsInvalidDataException()
    {
        using var gdb = ExtractedGdbFixture.Open();
        var layer = FileGdbReader.DiscoverLayers(gdb.Path).Single(candidate => candidate.Name == "point");
        var tablePath = Path.Join(gdb.Path, $"a{layer.FileNumber:x8}.gdbtable");
        var indexPath = Path.Join(gdb.Path, $"a{layer.FileNumber:x8}.gdbtablx");

        var originalTable = File.ReadAllBytes(tablePath);
        // Append a synthetic large row payload at the end of the table, containing embedded valid 4-byte
        // row-size prefixes so multiple distinct shifted offsets each read overlapping slices whose
        // cumulative size exceeds the table file length.
        var tableLengthBefore = originalTable.Length;
        var bigRowPayloadSize = Math.Max(originalTable.Length + 64, 512);
        var synthetic = new byte[tableLengthBefore + 4 + bigRowPayloadSize];
        originalTable.CopyTo(synthetic, 0);
        // First shifted row at tableLengthBefore: size = bigRowPayloadSize
        BinaryPrimitives.WriteInt32LittleEndian(synthetic.AsSpan(tableLengthBefore, 4), bigRowPayloadSize);
        // Second overlapping row at tableLengthBefore + 4: size = bigRowPayloadSize - 4
        BinaryPrimitives.WriteInt32LittleEndian(synthetic.AsSpan(tableLengthBefore + 4, 4), bigRowPayloadSize - 4);
        File.WriteAllBytes(tablePath, synthetic);

        const int entrySize = 4;
        const int trailerOffset = 16 + (1024 * entrySize);
        var forgedIndex = new byte[trailerOffset + 16];
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(0, 4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(8, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(12, 4), entrySize);
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(16, 4), tableLengthBefore);
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(20, 4), tableLengthBefore + 4);
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(trailerOffset + 4, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(forgedIndex.AsSpan(trailerOffset + 8, 4), 1);
        File.WriteAllBytes(indexPath, forgedIndex);

        using var reader = GdbTableReader.Open(tablePath);
        var act = () => reader.ReadRows().ToList();

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*overlapping row offsets*");
    }

    private sealed class ExtractedGdbFixture : IDisposable
    {
        private readonly string _root;

        private ExtractedGdbFixture(string root)
        {
            _root = root;
            Path = System.IO.Path.Join(root, "testopenfilegdb.gdb");
        }

        public string Path { get; }

        public static ExtractedGdbFixture Open()
        {
            var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), $"honua-gdb-wave4-{Guid.NewGuid():N}");
            ZipFile.ExtractToDirectory(
                System.IO.Path.Join(AppContext.BaseDirectory, "Features", "Import", "Fixtures", "testopenfilegdb.gdb.zip"),
                root);
            return new ExtractedGdbFixture(root);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
