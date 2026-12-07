// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ShapefileStructurePreviewTests
{
    private const int PartCountOffset = 8 + 36;
    private const int PointCountOffset = 8 + 40;
    private const int FirstPartOffset = 8 + 44;

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData(PointCountOffset, 500_000_000, "*500,000,000 points*")]
    [InlineData(PartCountOffset, 20_000_000, "*20,000,000 parts*")]
    public async Task PreviewFileAsync_RecordClaimsMoreThanItHolds_FailsBeforeReading(int offset, int claimed, string message)
    {
        var files = Square().Build();
        BinaryPrimitives.WriteInt32LittleEndian(files[".shp"].AsSpan(100 + offset), claimed);

        (await PreviewFailureAsync(files)).WithMessage(message);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_RecordContentLengthBeyondTheFile_FailsBeforeReading()
    {
        var files = Square().Build();
        BinaryPrimitives.WriteInt32BigEndian(files[".shp"].AsSpan(104), 512 * 1024 * 1024);

        (await PreviewFailureAsync(files)).WithMessage("*record 1 declares 1,073,741,824 bytes*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_DbfCutOffAt60Percent_FailsStatingTheCounts()
    {
        var files = ShapefileTestFiles.Points(1000).Build();
        var headerLength = BinaryPrimitives.ReadUInt16LittleEndian(files[".dbf"].AsSpan(8));
        files[".dbf"] = files[".dbf"][..(headerLength + (600 * 41))];

        (await PreviewFailureAsync(files)).WithMessage("*.dbf file is incomplete*1,000 records*only 600*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_MoreShapesThanDbfRecords_FailsStatingBothCounts()
    {
        var shapefile = ShapefileTestFiles.Points(3);
        shapefile.Rows.RemoveAt(2);

        (await PreviewFailureAsync(shapefile.Build())).WithMessage("*.shp file holds 3 shapes*.dbf file holds 2*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_DbfHeaderUndercountsRecords_Fails()
    {
        var files = ShapefileTestFiles.Points(3).Build();
        BinaryPrimitives.WriteInt32LittleEndian(files[".dbf"].AsSpan(4), 1);

        (await PreviewFailureAsync(files)).WithMessage("*declares 1 records but the file holds 3*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_DbfRecordLengthDisagreesWithFields_Fails()
    {
        var files = ShapefileTestFiles.Points(3).Build();
        BinaryPrimitives.WriteUInt16LittleEndian(files[".dbf"].AsSpan(10), 30);

        (await PreviewFailureAsync(files)).WithMessage("*fields take 41 bytes per record*declares records of 30 bytes*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_ShpCutOffMidRecord_Fails()
    {
        var files = ShapefileTestFiles.Points(3).Build();
        files[".shp"] = files[".shp"][..^10];

        (await PreviewFailureAsync(files)).WithMessage("*.shp file is incomplete*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_RecordTypeDiffersFromHeader_FailsNamingBoth()
    {
        var shapefile = ShapefileTestFiles.Points(2);
        shapefile.Shapes[1] = ShapefileTestFiles.PolygonRecord([(0, 0), (0, 1), (1, 1), (0, 0)]);

        (await PreviewFailureAsync(shapefile.Build())).WithMessage("*record 2 holds a Polygon*declares Point*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_PartOffsetBeyondThePoints_FailsBeforeReading()
    {
        var files = Square().Build();
        BinaryPrimitives.WriteInt32LittleEndian(files[".shp"].AsSpan(100 + FirstPartOffset), 1_000_000);

        (await PreviewFailureAsync(files)).WithMessage("*record 1 has part offsets outside its 5 points*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_DbfPaddedAfterItsEndMarker_Previews()
    {
        var files = ShapefileTestFiles.Points(3).Build();
        files[".dbf"] = [.. files[".dbf"], .. new byte[200]];
        await using var zip = ShapefileTestFiles.Zip(files);

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "data.zip");

        preview.SampleProperties.Values.Should().Contain("Name0000");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_ConsistentShapefile_Previews()
    {
        await using var zip = ShapefileTestFiles.Zip(ShapefileTestFiles.Points(3).Build());

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "data.zip");

        preview.SampleProperties.Values.Should().Contain("Name0000");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_DamagedRecordPastTheSample_PreviewsTheSampleWithoutReadingIt()
    {
        var shapefile = ShapefileTestFiles.Points(1000);
        shapefile.Shapes[500] = ShapefileTestFiles.PolygonRecord([(0, 0), (0, 1), (1, 1), (0, 0)]);
        await using var zip = ShapefileTestFiles.Zip(shapefile.Build());

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "data.zip");

        preview.TotalFeatureCount.Should().Be(100);
        preview.SampleProperties.Values.Should().Contain("Name0000");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_ShpLargerThanTheSampleCutOff_FailsFromItsHeader()
    {
        var files = ShapefileTestFiles.Points(1000).Build();
        files[".shp"] = files[".shp"][..^10];

        (await PreviewFailureAsync(files)).WithMessage("*.shp file is incomplete*");
    }

    private static ShapefileTestFiles Square()
    {
        var shapefile = new ShapefileTestFiles { ShapeType = 5 };
        shapefile.Shapes.Add(ShapefileTestFiles.PolygonRecord([(0, 0), (0, 10), (10, 10), (10, 0), (0, 0)]));
        shapefile.Rows.Add(["square"]);
        return shapefile;
    }

    private static async Task<FluentAssertions.Specialized.ExceptionAssertions<InvalidDataException>> PreviewFailureAsync(
        Dictionary<string, byte[]> files)
    {
        await using var zip = ShapefileTestFiles.Zip(files);
        var act = () => PreviewImportServiceFactory.Create().PreviewFileAsync(zip, "data.zip");
        return await act.Should().ThrowAsync<InvalidDataException>();
    }
}
