// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Reflection;
using FlatGeobuf;
using FlatGeobuf.NTS;
using FluentAssertions;
using Google.FlatBuffers;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Feature = NetTopologySuite.Features.Feature;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class FileImportGeometryWave3Tests
{
    // --- GEOM-1: FlatGeobuf internal FlatBuffer validation ---

    [UnitTest]
    [Operation(Operations.Import)]
    public void FlatGeobufStructure_OversizedInteriorVectorLength_ThrowsInvalidDataExceptionBeforeAllocation()
    {
        // 40-byte Feature frame with Geometry.xy declaring length = 0x10000000 (2 GiB).
        var frame = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), 12u); // root Feature table at 12
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 6);   // Feature vtable len
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), 8);   // Feature table len
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8, 2), 4);   // slot 4 (geometry) offset
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12, 4), 8);   // Feature vtable rel (12 - 4)
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16, 4), 12u); // geometry uoffset (28 - 16)
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(20, 2), 8);  // Geometry vtable len
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(22, 2), 8);  // Geometry table len
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(24, 2), 0);  // slot 4 (ends) absent
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(26, 2), 4);  // slot 6 (xy) offset
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(28, 4), 8);   // Geometry vtable rel (28 - 20)
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(32, 4), 4u); // xy uoffset (36 - 32)
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(36, 4), 0x10000000); // forged length

        using var stream = BuildFlatGeobufStream(BuildMinimalHeader(featureCount: 1, indexNodeSize: 0), frame);

        Action act = () => FlatGeobufStructure.Validate(stream, CancellationToken.None);

        act.Should().Throw<InvalidDataException>().WithMessage("*extends past the frame*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void FlatGeobufStructure_CyclicGeometryPartsOffset_ThrowsInvalidDataExceptionWithoutStackOverflow()
    {
        // 56-byte Feature frame where Geometry.parts[0] points back to the Geometry table itself.
        var frame = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), 12u);  // root Feature table at 12
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), 6);    // Feature vtable len
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), 8);    // Feature table len
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8, 2), 4);    // slot 4 (geometry)
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12, 4), 8);    // Feature vtable rel (12 - 4)
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16, 4), 24u); // geometry uoffset (40 - 16)
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(20, 2), 20);  // Geometry vtable len (slots 4..18)
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(22, 2), 8);   // Geometry table len
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(38, 2), 4);   // slot 18 (parts) offset
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(40, 4), 20);   // Geometry vtable rel (40 - 20)
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(44, 4), 4u);  // parts uoffset (48 - 44)
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(48, 4), 1);    // parts length = 1
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(52, 4), -12);  // parts[0] points back to 40

        using var stream = BuildFlatGeobufStream(BuildMinimalHeader(featureCount: 1, indexNodeSize: 0), frame);

        Action act = () => FlatGeobufStructure.Validate(stream, CancellationToken.None);

        act.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void FlatGeobufStructure_DeepGeometryPartsNesting_ThrowsInvalidDataException()
    {
        var current = new GeometryT
        {
            Type = FlatGeobuf.GeometryType.Point,
            Xy = [0.0, 0.0]
        };
        for (var i = 0; i < 35; i++)
        {
            current = new GeometryT
            {
                Type = FlatGeobuf.GeometryType.GeometryCollection,
                Parts = [current]
            };
        }

        var builder = new FlatBufferBuilder(2048);
        builder.FinishSizePrefixed(FlatGeobuf.Feature.Pack(builder, new FeatureT { Geometry = current }).Value);
        var sizePrefixedFeature = builder.SizedByteArray();

        using var stream = new MemoryStream();
        stream.Write(Constants.MagicBytes);
        stream.Write(BuildMinimalHeader(featureCount: 1, indexNodeSize: 0));
        stream.Write(sizePrefixedFeature);
        stream.Position = 0;

        Action act = () => FlatGeobufStructure.Validate(stream, CancellationToken.None);

        act.Should().Throw<InvalidDataException>().WithMessage("*nesting depth*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void FlatGeobufStructure_IndexCalcSizeOverflow_ThrowsInvalidDataException()
    {
        using var stream = new MemoryStream();
        stream.Write(Constants.MagicBytes);
        stream.Write(BuildMinimalHeader(featureCount: 1UL << 50, indexNodeSize: 16));
        stream.Position = 0;

        Action act = () => FlatGeobufStructure.Validate(stream, CancellationToken.None);

        act.Should().Throw<InvalidDataException>().WithMessage("*overflows*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_FlatGeobuf_EnforcesConfiguredImportLimits()
    {
        var bytes = BuildFourVertexLineFlatGeobufBytes();

        await using var restrictedStream = new MemoryStream(bytes);
        var restrictedService = CreateService(new ImportLimits { MaxVertices = 2 });
        Func<Task> act = () => restrictedService.PreviewFileAsync(restrictedStream, "line.fgb");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*exceeds the maximum allowed*");

        await using var allowedStream = new MemoryStream(bytes);
        var allowedService = CreateService(new ImportLimits { MaxVertices = 10 });
        var preview = await allowedService.PreviewFileAsync(allowedStream, "line.fgb");

        preview.TotalFeatureCount.Should().Be(1);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task ReadImportFeatures_FlatGeobuf_EnforcesConfiguredImportLimits()
    {
        await using var stream = new MemoryStream(BuildFourVertexLineFlatGeobufBytes());
        var service = CreateService(new ImportLimits { MaxVertices = 2 });
        var features = new List<IFeature>();

        Func<Task> act = async () =>
        {
            await foreach (var feature in InvokeReadImportFeatures(service, stream, SupportedFileFormat.FlatGeobuf))
            {
                features.Add(feature);
            }
        };

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*exceeds the maximum allowed*");
        features.Should().BeEmpty();
    }

    // --- GEOM-4 / GEOM-6 / GEOM-7: StreamingFileImportService Batch & Validation ---

    [UnitTest]
    [Operation(Operations.Import)]
    public void CreateWkb_PolygonCrossingZeroAnd180_DoesNotThrowTopologyException()
    {
        var service = CreateService(new ImportLimits());
        var polygon = new WKTReader().Read("POLYGON ((170 0, -170 0, -170 20, -10 20, 10 10, 170 20, 170 0))");
        polygon.SRID = 4326;
        var feature = new Feature(polygon, new AttributesTable());

        var result = InvokeCreateWkb(service, feature, targetSrid: 4326);

        result.Skipped.Should().BeFalse();
        result.Wkb.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void CreateWkb_InfiniteMOrdinate_IsRejectedByValidation()
    {
        var service = CreateService(new ImportLimits { ValidateGeometry = true, SkipInvalidGeometry = true });
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var point = factory.CreatePoint(new CoordinateM(10, 20, double.PositiveInfinity));
        var feature = new Feature(point, new AttributesTable());

        var result = InvokeCreateWkb(service, feature, targetSrid: 4326);

        result.Skipped.Should().BeTrue();
        result.Wkb.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void CreateWkb_PolygonMClippedToWebMercator_WritesFiniteMOrdinates()
    {
        var service = CreateService(new ImportLimits());
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var polygon = factory.CreatePolygon(
        [
            new CoordinateM(0, 80, 10),
            new CoordinateM(10, 80, 20),
            new CoordinateM(10, 89, 30),
            new CoordinateM(0, 89, 40),
            new CoordinateM(0, 80, 10)
        ]);
        var feature = new Feature(polygon, new AttributesTable());

        var result = InvokeCreateWkb(service, feature, targetSrid: 3857);

        result.Skipped.Should().BeFalse();
        var written = new WKBReader().Read(result.Wkb!);
        written.Coordinates.Should().AllSatisfy(coord => double.IsFinite(coord.M).Should().BeTrue());
    }

    private static byte[] BuildMinimalHeader(ulong featureCount, ushort indexNodeSize)
    {
        var builder = new FlatBufferBuilder(256);
        FlatGeobuf.Header.StartHeader(builder);
        FlatGeobuf.Header.AddGeometryType(builder, FlatGeobuf.GeometryType.Unknown);
        FlatGeobuf.Header.AddFeaturesCount(builder, featureCount);
        FlatGeobuf.Header.AddIndexNodeSize(builder, indexNodeSize);
        var offset = FlatGeobuf.Header.EndHeader(builder);
        builder.FinishSizePrefixed(offset.Value);
        return builder.SizedByteArray();
    }

    private static MemoryStream BuildFlatGeobufStream(byte[] sizePrefixedHeader, byte[] rawFeatureFrame)
    {
        var stream = new MemoryStream();
        stream.Write(Constants.MagicBytes);
        stream.Write(sizePrefixedHeader);
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)rawFeatureFrame.Length);
        stream.Write(prefix);
        stream.Write(rawFeatureFrame);
        stream.Position = 0;
        return stream;
    }

    private static StreamingFileImportService CreateService(ImportLimits limits)
        => new(
            new ThrowingConnectionProvider(),
            new NoopCrsDetectionService(),
            new TestFileFormatDetectionService(),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            limits: limits);

    private static byte[] BuildFourVertexLineFlatGeobufBytes()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var line = factory.CreateLineString(
        [
            new Coordinate(0, 0),
            new Coordinate(1, 0),
            new Coordinate(1, 1),
            new Coordinate(0, 1)
        ]);
        var collection = new FeatureCollection
        {
            new Feature(line, new AttributesTable { { "name", "four-vertex-line" } })
        };

        return FeatureCollectionConversions.Serialize(collection, FlatGeobuf.GeometryType.LineString);
    }

    private static IAsyncEnumerable<IFeature> InvokeReadImportFeatures(
        StreamingFileImportService service,
        Stream source,
        SupportedFileFormat format)
    {
        var contextType = typeof(StreamingFileImportService).GetNestedType(
            "FeatureReadContext",
            BindingFlags.NonPublic);
        var context = Activator.CreateInstance(
            contextType!,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [source, format, ImportLoadMode.Replace],
            culture: null);
        contextType!.GetProperty("Request")!.SetValue(
            context,
            new ImportRequest { FileName = "line.fgb", TableName = "lines" });
        var method = typeof(StreamingFileImportService).GetMethod(
            "ReadImportFeatures",
            BindingFlags.Instance | BindingFlags.NonPublic);
        return (IAsyncEnumerable<IFeature>)method!.Invoke(service, [context!, CancellationToken.None])!;
    }

    private static (byte[]? Wkb, bool Skipped) InvokeCreateWkb(
        StreamingFileImportService service,
        IFeature feature,
        int targetSrid)
    {
        var tallyType = typeof(StreamingFileImportService).GetNestedType(
            "GeometryRepairTally",
            BindingFlags.NonPublic);
        var tally = Activator.CreateInstance(tallyType!, nonPublic: true);
        var method = typeof(StreamingFileImportService).GetMethod(
            "CreateWkb",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var raw = method!.Invoke(service, [feature, new WKBWriter(), tally!, targetSrid]);
        var type = raw!.GetType();
        return (
            (byte[]?)type.GetProperty("Wkb")!.GetValue(raw),
            (bool)type.GetProperty("Skipped")!.GetValue(raw)!);
    }
}
