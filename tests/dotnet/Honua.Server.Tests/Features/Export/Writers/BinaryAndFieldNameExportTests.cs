// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;
using WkbWriter = NetTopologySuite.IO.WKBWriter;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed class BinaryAndFieldNameExportTests
{
    private static readonly byte[] SampleBytes = [0xDE, 0xAD, 0xBE, 0xEF];
    private static readonly string SampleBase64 = Convert.ToBase64String(SampleBytes);

    [Fact]
    public async Task CsvExportWriter_BinaryByteArray_WritesBase64NotTypeName()
    {
        var feature = Feature.Create(
            1,
            CreatePointWkb(),
            ImmutableDictionary<string, object?>.Empty.Add("payload", SampleBytes));

        await using var output = new MemoryStream();
        var written = await CsvExportWriter.WriteAsync(
            output,
            ToAsyncEnumerable(feature),
            [new ExportField("payload", ExportFieldType.Binary, true)],
            CancellationToken.None);

        written.Should().Be(1);
        var csv = Encoding.UTF8.GetString(output.ToArray());
        csv.Should().Contain(SampleBase64);
        csv.Should().NotContain("System.Byte[]");
    }

    [Fact]
    public async Task ShapefileExportWriter_BinaryByteArray_WritesBase64NotTypeName()
    {
        var feature = Feature.Create(
            1,
            CreatePointWkb(),
            ImmutableDictionary<string, object?>.Empty.Add("payload", SampleBytes));

        await using var output = new MemoryStream();
        var result = await ShapefileExportWriter.WriteAsync(
            output,
            ToAsyncEnumerable(feature),
            [new ExportField("payload", ExportFieldType.Binary, true)],
            ExportGeometryType.Point,
            prjWkt: null,
            NullLogger.Instance,
            CancellationToken.None);

        result.WrittenCount.Should().Be(1);
        var exportedValue = ReadSingleShapefileAttribute(output, "payload");
        exportedValue.Should().Be(SampleBase64);
    }

    [Fact]
    public async Task ShapefileExportWriter_NonAsciiFieldName_PreservesValidUtf8FieldNamesWithin10Bytes()
    {
        var feature = Feature.Create(
            1,
            CreatePointWkb(),
            ImmutableDictionary<string, object?>.Empty
                .Add("österreich", "at")
                .Add("日本語テスト", "jp"));

        await using var output = new MemoryStream();
        var result = await ShapefileExportWriter.WriteAsync(
            output,
            ToAsyncEnumerable(feature),
            [
                new ExportField("österreich", ExportFieldType.String, true),
                new ExportField("日本語テスト", ExportFieldType.String, true)
            ],
            ExportGeometryType.Point,
            prjWkt: null,
            NullLogger.Instance,
            CancellationToken.None);

        result.WrittenCount.Should().Be(1);
        AssertUtf8FieldNamesAndValues(output, ["at", "jp"]);
    }

    [Fact]
    public void Wfs20Handler_ConvertToInvariantString_BinaryByteArray_WritesUnquotedBase64()
    {
        var method = typeof(Wfs20Handler).GetMethod(
            "ConvertToInvariantString",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var actual = (string)method.Invoke(null, [SampleBytes])!;

        actual.Should().Be(SampleBase64);
    }

    private static void AssertUtf8FieldNamesAndValues(MemoryStream zipStream, string[] expectedValues)
        => WithShapefileReader(zipStream, reader =>
        {
            reader.Fields.Should().HaveCount(expectedValues.Length);
            reader.Fields.Select(f => Encoding.UTF8.GetByteCount(f.Name)).Should().OnlyContain(b => b <= 10);
            reader.Read(out _, out var exported).Should().BeTrue();
            for (var i = 0; i < expectedValues.Length; i++)
            {
                exported!.Attributes.GetOptionalValue(reader.Fields[i].Name).Should().Be(expectedValues[i]);
            }
        });

    private static object? ReadSingleShapefileAttribute(MemoryStream zipStream, string fieldName)
    {
        object? value = null;
        WithShapefileReader(zipStream, reader =>
        {
            reader.Read(out _, out var exported).Should().BeTrue();
            value = exported!.Attributes.GetOptionalValue(fieldName);
        });
        return value;
    }

    private static void WithShapefileReader(MemoryStream zipStream, Action<ShapefileReader> assert)
    {
        zipStream.Position = 0;
        var extractedDir = Path.Join(Path.GetTempPath(), "honua-shp-bin-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractedDir);
        try
        {
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true))
            {
                zip.ExtractToDirectory(extractedDir);
            }

            using var reader = Shapefile.OpenRead(
                Directory.GetFiles(extractedDir, "*.shp").Single(),
                new ShapefileReaderOptions { Encoding = Encoding.UTF8 });
            assert(reader);
        }
        finally
        {
            Directory.Delete(extractedDir, recursive: true);
        }
    }

    private static byte[] CreatePointWkb()
        => new WkbWriter().Write(new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(1, 2)));

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(params Feature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }

        await Task.CompletedTask;
    }
}
