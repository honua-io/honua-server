// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;
using WkbWriter = NetTopologySuite.IO.WKBWriter;

namespace Honua.Server.Tests.Features.Export.Writers;

public sealed class BinaryAndFieldNameExportTests
{
    private static readonly byte[] SampleBytes = [0xDE, 0xAD, 0xBE, 0xEF];
    private static readonly string SampleBase64 = Convert.ToBase64String(SampleBytes);

    [UnitTest]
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

    [UnitTest]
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

    [UnitTest]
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

    [UnitTest]
    public void Wfs20Handler_ConvertToInvariantString_BinaryByteArray_WritesUnquotedBase64()
    {
        var method = typeof(Wfs20Handler).GetMethod(
            "ConvertToInvariantString",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var actual = (string)method.Invoke(null, [SampleBytes])!;

        actual.Should().Be(SampleBase64);
    }

    private static void AssertUtf8FieldNamesAndValues(MemoryStream zipStream, string[] expectedValues)
    {
        var fields = ReadFirstDbfRecord(zipStream);
        fields.Should().HaveCount(expectedValues.Length);
        fields.Select(f => Encoding.UTF8.GetByteCount(f.Name)).Should().OnlyContain(b => b <= 10);
        fields.Select(f => f.Value).Should().Equal(expectedValues);
    }

    private static string? ReadSingleShapefileAttribute(MemoryStream zipStream, string fieldName)
        => ReadFirstDbfRecord(zipStream).SingleOrDefault(f => f.Name == fieldName).Value;

    private static List<(string Name, string Value)> ReadFirstDbfRecord(MemoryStream zipStream)
    {
        zipStream.Position = 0;
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        var dbfEntry = zip.Entries.Single(entry => entry.FullName.EndsWith(".dbf", StringComparison.OrdinalIgnoreCase));
        using var dbfStream = dbfEntry.Open();
        using var buffer = new MemoryStream();
        dbfStream.CopyTo(buffer);
        var bytes = buffer.ToArray();

        var recordCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        recordCount.Should().Be(1);
        var headerLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8, 2));
        var descriptors = new List<(string Name, int Length)>();
        for (var offset = 32; offset < headerLength && bytes[offset] != 0x0D; offset += 32)
        {
            var rawName = bytes.AsSpan(offset, 11);
            var end = rawName.IndexOf((byte)0);
            var name = Encoding.UTF8.GetString(end >= 0 ? rawName[..end] : rawName);
            descriptors.Add((name, bytes[offset + 16]));
        }

        var cursor = headerLength + 1;
        var values = new List<(string Name, string Value)>(descriptors.Count);
        foreach (var (name, length) in descriptors)
        {
            values.Add((name, Encoding.UTF8.GetString(bytes.AsSpan(cursor, length)).Trim()));
            cursor += length;
        }

        return values;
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
