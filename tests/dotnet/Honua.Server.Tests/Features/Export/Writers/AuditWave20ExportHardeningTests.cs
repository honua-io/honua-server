// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;
using WkbWriter = NetTopologySuite.IO.WKBWriter;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed class AuditWave20ExportHardeningTests
{
    private const int PolyLineZMShapeType = 13;
    private const int PolyLineMShapeType = 23;

    [UnitTest]
    public async Task ShapefileExportWriter_LineStringWithZOnlyOnLaterVertex_WritesPolyLineZMAndPreservesZ()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var sequence = factory.CoordinateSequenceFactory.Create(2, Ordinates.XYZ);
        sequence.SetX(0, 0);
        sequence.SetY(0, 0);
        sequence.SetZ(0, double.NaN);
        sequence.SetX(1, 1);
        sequence.SetY(1, 2);
        sequence.SetZ(1, 12.5);
        var line = factory.CreateLineString(sequence);
        var wkb = new WkbWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: true, emitM: false).Write(line);

        var (shapeType, exported) = await WriteAndReadSingleLineAsync(wkb);

        shapeType.Should().Be(PolyLineZMShapeType);
        exported.Coordinates[1].Z.Should().BeApproximately(12.5, 1e-9);
    }

    [UnitTest]
    public async Task ShapefileExportWriter_LineStringWithMOnlyOnLaterVertex_WritesPolyLineMAndPreservesM()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var sequence = factory.CoordinateSequenceFactory.Create(2, Ordinates.XYM);
        sequence.SetX(0, 0);
        sequence.SetY(0, 0);
        sequence.SetM(0, double.NaN);
        sequence.SetX(1, 1);
        sequence.SetY(1, 2);
        sequence.SetM(1, 7.25);
        var line = factory.CreateLineString(sequence);
        var wkb = new WkbWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: true).Write(line);

        var (shapeType, exported) = await WriteAndReadSingleLineAsync(wkb);

        shapeType.Should().Be(PolyLineMShapeType);
        exported.Coordinates[1].M.Should().BeApproximately(7.25, 1e-9);
    }

    [UnitTheory]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("Date")]
    public void CsvOutputFormat_ParseFieldType_RejectsUndefinedNumericEnumValues(string typeName)
    {
        var method = typeof(CsvOutputFormat).GetMethod("ParseFieldType", BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        var parsed = (ExportFieldType)method!.Invoke(null, [typeName])!;

        var expected = string.Equals(typeName, "Date", StringComparison.Ordinal)
            ? ExportFieldType.Date
            : ExportFieldType.Unknown;
        parsed.Should().Be(expected);
    }

    private static async Task<(int ShapeType, Geometry Geometry)> WriteAndReadSingleLineAsync(byte[] wkb)
    {
        var feature = Feature.Create(1, wkb, ImmutableDictionary<string, object?>.Empty.Add("name", "later-ordinate"));
        await using var output = new MemoryStream();
        await ShapefileExportWriter.WriteAsync(
            output,
            ToAsyncEnumerable(feature),
            [new ExportField("name", ExportFieldType.String, true)],
            ExportGeometryType.LineString,
            prjWkt: null,
            NullLogger.Instance,
            CancellationToken.None);

        output.Position = 0;
        var extractedDir = Path.Join(Path.GetTempPath(), "honua-shp-w20", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractedDir);
        try
        {
            using (var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
            {
                zip.ExtractToDirectory(extractedDir);
            }

            var shpPath = Directory.GetFiles(extractedDir, "*.shp").Single();
            var header = await File.ReadAllBytesAsync(shpPath);
            var shapeType = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32, 4));
            var encoding = await ShapefileTextEncoding.ResolveAsync(shpPath, CancellationToken.None);
            await foreach (var exported in ShapefileFeatureReader.ReadAsync(shpPath, encoding.Encoding, CancellationToken.None))
            {
                return (shapeType, exported.Geometry!);
            }

            throw new InvalidOperationException("Expected one exported shapefile feature.");
        }
        finally
        {
            Directory.Delete(extractedDir, recursive: true);
        }
    }

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(params Feature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }

        await Task.CompletedTask;
    }
}
