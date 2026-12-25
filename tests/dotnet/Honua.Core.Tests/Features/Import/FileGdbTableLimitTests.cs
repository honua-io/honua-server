// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Core.Tests.Features.Import;

[Collection(ProcessMeasurement.Name)]
public sealed class FileGdbTableLimitTests : IDisposable
{
    private const int FileHeaderLength = 40;
    private const int RowsPerBlock = 1024;
    private const int OffsetSize = 5;
    private const byte StringField = 4;
    private const byte Int32Field = 1;
    private const byte NullableWithDefault = 0b101;

    private readonly string _directory = Directory.CreateTempSubdirectory("honua-gdb-limit-").FullName;

    [UnitTheory]
    [InlineData(StringField)]
    [InlineData(Int32Field)]
    public void Open_FieldDefaultLongerThanTheTable_IsRefusedWithoutReservingItsLength(byte fieldType)
    {
        const long declaredLength = 500_000_000;
        const long allocationAllowance = 20_000_000;
        var tablePath = WriteTable(FieldWithDefault(fieldType, declaredLength, storedLength: 4), rowCount: 0);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        var open = () => GdbTableReader.Open(tablePath);

        open.Should().Throw<InvalidDataException>().WithMessage("*default value*");
        (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore).Should().BeLessThan(allocationAllowance);
    }

    [UnitTheory]
    [InlineData(StringField)]
    [InlineData(Int32Field)]
    public void Open_FieldWithDefault_ReadsTheFieldAfterIt(byte fieldType)
    {
        var fields = FieldWithDefault(fieldType, declaredLength: 4, storedLength: 4).Concat(PlainField("AFTER")).ToArray();

        using var table = GdbTableReader.Open(WriteTable(fields, rowCount: 0, fieldCount: 2));

        table.Fields.Select(field => field.Name).Should().Equal("FIELD", "AFTER");
    }

    [UnitTest]
    public void ReadRows_ManyRows_KeepsLittleMemoryForTheRowsAlreadyRead()
    {
        const int rowCount = 2048 * RowsPerBlock;
        const long retainedAllowance = 25_000_000;
        using var table = GdbTableReader.Open(WriteTable(PlainField("VALUE"), rowCount));
        var retainedBefore = GC.GetTotalMemory(forceFullCollection: true);
        var retained = 0L;
        var rows = 0;

        foreach (var row in table.ReadRows())
        {
            if (++rows == rowCount)
            {
                retained = GC.GetTotalMemory(forceFullCollection: true) - retainedBefore;
            }
        }

        rows.Should().Be(rowCount);
        retained.Should().BeLessThan(retainedAllowance);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string WriteTable(byte[] fields, int rowCount, short fieldCount = 1)
    {
        const int version = 3;
        const int rowLength = 5;
        var path = Path.Join(_directory, "a00000009.gdbtable");
        using (var table = new BinaryWriter(File.Create(path)))
        {
            table.Write(version);
            table.Write(rowCount);
            table.Write(new byte[24]);
            table.Write((long)FileHeaderLength);
            table.Write(fields.Length);
            table.Write(version);
            table.Write(0);
            table.Write(fieldCount);
            table.Write(fields);
            var firstRow = table.BaseStream.Position;
            for (var row = 0; row < rowCount; row++)
            {
                table.Write(rowLength);
                table.Write((byte)0);
                table.Write(row);
            }

            WriteIndex(Path.ChangeExtension(path, ".gdbtablx"), firstRow, rowCount);
        }

        return path;
    }

    private static void WriteIndex(string path, long firstRow, int rowCount)
    {
        const int version = 3;
        const int storedRowLength = 9;
        var blocks = rowCount / RowsPerBlock;
        using var index = new BinaryWriter(File.Create(path));
        index.Write(version);
        index.Write(blocks);
        index.Write(rowCount);
        index.Write(OffsetSize);
        var offset = new byte[sizeof(long)];
        for (var row = 0L; row < rowCount; row++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(offset, firstRow + (row * storedRowLength));
            index.Write(offset.AsSpan(0, OffsetSize));
        }

        index.Write(0);
        index.Write(blocks);
        index.Write(blocks);
        index.Write(0);
    }

    private static byte[] FieldWithDefault(byte fieldType, long declaredLength, int storedLength)
    {
        using var field = new MemoryStream();
        using var writer = new BinaryWriter(field);
        WriteFieldName(writer, "FIELD");
        writer.Write(fieldType);
        if (fieldType == StringField)
        {
            writer.Write(255);
        }
        else
        {
            writer.Write((byte)4);
        }

        writer.Write(NullableWithDefault);
        writer.Write7BitEncodedInt64(declaredLength);
        writer.Write(new byte[storedLength]);
        writer.Flush();
        return field.ToArray();
    }

    private static byte[] PlainField(string name)
    {
        using var field = new MemoryStream();
        using var writer = new BinaryWriter(field);
        WriteFieldName(writer, name);
        writer.Write(Int32Field);
        writer.Write((byte)4);
        writer.Write((byte)1);
        writer.Flush();
        return field.ToArray();
    }

    private static void WriteFieldName(BinaryWriter writer, string name)
    {
        writer.Write((byte)name.Length);
        writer.Write(Encoding.Unicode.GetBytes(name));
        writer.Write((byte)0);
    }
}
