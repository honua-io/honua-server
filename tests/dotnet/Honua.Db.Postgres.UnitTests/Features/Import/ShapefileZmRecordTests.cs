// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ShapefileZmRecordTests
{
    private const double Elevation = 7;
    private static readonly (double X, double Y)[] _square = [(0, 0), (0, 10), (10, 10), (10, 0), (0, 0)];

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData(11, 0)]
    [InlineData(11, 1)]
    [InlineData(13, 0)]
    [InlineData(13, 1)]
    [InlineData(15, 0)]
    [InlineData(15, 1)]
    [InlineData(18, 0)]
    [InlineData(18, 1)]
    [InlineData(21, 1)]
    [InlineData(23, 1)]
    [InlineData(25, 1)]
    [InlineData(28, 1)]
    public async Task ReadShapefile_ZAndMRecords_AreAcceptedAndRead(int shapeType, int measureSections)
    {
        var feature = (await ReadAsync(shapeType, ZmRecord(shapeType, measureSections))).Should().ContainSingle().Subject;

        feature.Should().NotBeOfType<UnreadableSourceFeature>();
        feature.Geometry!.IsEmpty.Should().BeFalse();
        if (HasZ(shapeType))
        {
            feature.Geometry.Coordinate.Z.Should().Be(Elevation);
        }
    }

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData(11)]
    [InlineData(13)]
    [InlineData(15)]
    [InlineData(18)]
    public async Task ReadShapefile_ZRecordWithoutItsZSection_FailsAsDamaged(int shapeType)
    {
        var record = ZmRecord(shapeType, 0);
        var withoutZ = record[..(record.Length - ZSectionLength(shapeType))];

        var act = () => ReadAsync(shapeType, withoutZ);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*record 1*");
    }

    private static bool HasZ(int shapeType) => shapeType is 11 or 13 or 15 or 18;

    private static int PointCount(int shapeType) => shapeType switch
    {
        11 or 21 => 1,
        18 or 28 => 2,
        _ => _square.Length
    };

    private static int ZSectionLength(int shapeType)
        => shapeType == 11 ? 8 : 16 + (8 * PointCount(shapeType));

    private static byte[] ZmRecord(int shapeType, int measureSections)
    {
        using var record = new MemoryStream();
        Write(record, shapeType);
        var points = _square.Take(PointCount(shapeType)).ToArray();
        WriteXy(record, shapeType, points);
        if (HasZ(shapeType))
        {
            WriteOrdinates(record, shapeType, points.Length, Elevation);
        }

        for (var section = 0; section < measureSections; section++)
        {
            WriteOrdinates(record, shapeType, points.Length, 3);
        }

        return record.ToArray();
    }

    private static void WriteXy(MemoryStream record, int shapeType, (double X, double Y)[] points)
    {
        if (shapeType is not (11 or 21))
        {
            WriteDoubles(record, 0, 0, 10, 10);
            if (shapeType is not (18 or 28))
            {
                Write(record, 1);
            }

            Write(record, points.Length);
            if (shapeType is not (18 or 28))
            {
                Write(record, 0);
            }
        }

        foreach (var (x, y) in points)
        {
            WriteDoubles(record, x, y);
        }
    }

    private static void WriteOrdinates(MemoryStream record, int shapeType, int pointCount, double value)
    {
        if (shapeType is not (11 or 21))
        {
            WriteDoubles(record, value, value);
        }

        WriteDoubles(record, Enumerable.Repeat(value, pointCount).ToArray());
    }

    private static void Write(MemoryStream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteDoubles(MemoryStream stream, params double[] values)
    {
        Span<byte> bytes = stackalloc byte[sizeof(double)];
        foreach (var value in values)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
            stream.Write(bytes);
        }
    }

    private static Task<List<IFeature>> ReadAsync(int shapeType, byte[] record)
    {
        var shapefile = new ShapefileTestFiles { ShapeType = shapeType };
        shapefile.Shapes.Add(record);
        shapefile.Rows.Add(["zm"]);
        return shapefile.ReadFeaturesAsync();
    }
}
