// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed class FileGdbTemporalTypesTests
{
    [UnitTest]
    public void ReadRows_TemporalFieldTypes14And15And16_PreserveValuesAndDoNotShiftTrailingColumns()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"honua-gdb-temporal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var tablePath = Path.Combine(dir, "a00000010.gdbtable");
            var indexPath = Path.Combine(dir, "a00000010.gdbtablx");
            var expected = new TemporalRowData
            {
                Date = new DateOnly(2026, 3, 15),
                Time = new DateTime(1899, 12, 30, 9, 45, 0),
                Timestamp = new DateTime(2026, 3, 15, 14, 30, 0),
                OffsetMinutes = -300,
                TrailingValue = 424242
            };

            var rowOffset = WriteTableFile(tablePath, expected);
            WriteIndexFile(indexPath, rowOffset);

            using var reader = GdbTableReader.Open(tablePath);
            ((byte)reader.Fields.Single(f => f.Name == "DAY").FieldType).Should().Be(14);
            ((byte)reader.Fields.Single(f => f.Name == "TOD").FieldType).Should().Be(15);
            ((byte)reader.Fields.Single(f => f.Name == "TS_OFF").FieldType).Should().Be(16);

            var row = reader.ReadRows().Should().ContainSingle().Subject;
            row["DAY"].Should().Be(expected.Date);
            row["TOD"].Should().Be(expected.Time);
            row["TS_OFF"].Should().Be(new DateTimeOffset(expected.Timestamp, TimeSpan.FromMinutes(expected.OffsetMinutes)));
            row["TRAIL"].Should().Be(expected.TrailingValue, "reading the 2 offset bytes of type 16 must keep trailing columns aligned");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed record TemporalRowData
    {
        public required DateOnly Date { get; init; }
        public required DateTime Time { get; init; }
        public required DateTime Timestamp { get; init; }
        public required short OffsetMinutes { get; init; }
        public required int TrailingValue { get; init; }
    }

    private static uint WriteTableFile(string path, TemporalRowData sample)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        writer.Write(3); // table version
        writer.Write(1); // row count
        writer.Write(new byte[24]);
        writer.Write(40L); // field description offset

        var descBytes = BuildFieldDescriptions();
        writer.Write(descBytes.Length);
        writer.Write(descBytes);

        var rowOffset = (uint)stream.Position;
        var rowBytes = BuildRowBytes(sample);
        writer.Write(rowBytes.Length);
        writer.Write(rowBytes);
        return rowOffset;
    }

    private static byte[] BuildFieldDescriptions()
    {
        using var desc = new MemoryStream();
        using var dw = new BinaryWriter(desc, Encoding.UTF8, leaveOpen: true);
        dw.Write(4); // field description version
        dw.Write(0u); // non-spatial layer
        dw.Write((ushort)5); // OID, DAY, TOD, TS_OFF, TRAIL
        WriteObjectIdField(dw, "OID");
        WriteGenericField(dw, "DAY", ((byte)14, (byte)8));
        WriteGenericField(dw, "TOD", ((byte)15, (byte)8));
        WriteGenericField(dw, "TS_OFF", ((byte)16, (byte)10));
        WriteGenericField(dw, "TRAIL", ((byte)GdbFieldType.Int32, (byte)4));
        dw.Flush();
        return desc.ToArray();
    }

    private static byte[] BuildRowBytes(TemporalRowData sample)
    {
        using var row = new MemoryStream();
        using var rw = new BinaryWriter(row, Encoding.UTF8, leaveOpen: true);
        rw.Write((byte)0); // null bitmap for 4 nullable fields (none null)
        rw.Write(sample.Date.ToDateTime(TimeOnly.MinValue).ToOADate());
        rw.Write(sample.Time.ToOADate());
        rw.Write(sample.Timestamp.ToOADate());
        rw.Write(sample.OffsetMinutes);
        rw.Write(sample.TrailingValue);
        rw.Flush();
        return row.ToArray();
    }

    private static void WriteObjectIdField(BinaryWriter writer, string name)
    {
        writer.Write((byte)name.Length);
        writer.Write(Encoding.Unicode.GetBytes(name));
        writer.Write((byte)0); // alias length
        writer.Write((byte)GdbFieldType.ObjectId);
        writer.Write((byte)4); // width
        writer.Write((byte)2); // non-nullable
    }

    private static void WriteGenericField(BinaryWriter writer, string name, (byte FieldType, byte Width) spec)
    {
        writer.Write((byte)name.Length);
        writer.Write(Encoding.Unicode.GetBytes(name));
        writer.Write((byte)0); // alias length
        writer.Write(spec.FieldType);
        writer.Write(spec.Width);
        writer.Write((byte)1); // nullable, no default
    }

    private static void WriteIndexFile(string path, uint rowOffset)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(3); // table version
        writer.Write(1); // stored blocks
        writer.Write(1); // highest object id
        writer.Write(4); // offset size in bytes
        writer.Write(rowOffset);
        for (var i = 1; i < 1024; i++)
        {
            writer.Write(0u);
        }

        // Version 3 trailer: mapWords=0, totalBlocks=1, storedBlocks=1, reserved=0.
        writer.Write(0);
        writer.Write(1);
        writer.Write(1);
        writer.Write(0);
    }
}
