// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Services.FileGdb;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

[Collection(ProcessMemoryMeasurement.Name)]
public sealed class ImportReaderLimitTests
{
    private const int VertexLimit = 100_000;
    private static readonly TimeSpan _linearTimeAllowance = TimeSpan.FromSeconds(5);

    [UnitTest]
    public async Task ReadFeaturesAsync_GeometryOverVertexLimit_IsRefusedBeforeItsCoordinatesAreBuilt()
    {
        const int positions = 4_000_000;
        const long allocationAllowance = 340L * 1024 * 1024;
        using var stream = Utf8(FeatureCollection(LineCoordinates(positions)));
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        var feature = (await ReadGeoJsonAsync(stream)).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("vertex count (4,000,000)").And.Contain("100,000");
        (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore).Should().BeLessThan(allocationAllowance);
    }

    [UnitTest]
    public async Task ReadFeaturesAsync_GeometryAtVertexLimit_IsRead()
    {
        using var stream = Utf8(FeatureCollection(LineCoordinates(VertexLimit)));

        var feature = (await ReadGeoJsonAsync(stream)).Should().ContainSingle().Subject;

        feature.Geometry!.NumPoints.Should().Be(VertexLimit);
    }

    [UnitTest]
    public async Task ReadFeaturesAsync_NumberArraysOutsideTheCoordinates_AreNotCountedAsPositions()
    {
        var measurements = string.Join(',', Enumerable.Repeat("[1,2]", VertexLimit + 1));
        using var stream = Utf8(
            $$$"""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"coordinates":[{{{measurements}}}]},"geometry":{"type":"Point","coordinates":[1,2]}}]}""");

        (await ReadGeoJsonAsync(stream)).Should().ContainSingle().Which.Geometry.Should().BeOfType<Point>();
    }

    [UnitTest]
    public async Task ReadFeaturesAsync_LongTextProperty_IsReadInFewReads()
    {
        const int textLength = 16 * 1024 * 1024;
        var text = new string('a', textLength);
        using var stream = new ReadCountingStream(Encoding.UTF8.GetBytes(
            $$$"""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"note":"{{{text}}}"},"geometry":{"type":"Point","coordinates":[1,2]}}]}"""));

        var feature = (await ReadGeoJsonAsync(stream)).Should().ContainSingle().Subject;

        feature.Attributes["note"].Should().BeOfType<string>().Which.Length.Should().Be(textLength);
        stream.Reads.Should().BeLessThan(40, "each read doubles the data held for an unfinished value");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CsvHeaderOverColumnLimit_IsRefused()
    {
        using var stream = Utf8(string.Join(',', Enumerable.Range(0, 20_001).Select(Column)) + "\n1\n");

        var read = () => CollectAsync(CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None));

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*20,001 columns*10,000*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_WideCsv_KeepsEveryColumn()
    {
        const int columns = 1_500;
        var header = string.Join(',', Enumerable.Range(0, columns).Select(Column));
        var row = string.Join(',', Enumerable.Range(0, columns).Select(index => $"\"v,\"\"{index}\"\"\""));
        using var stream = Utf8($"{header}\n{row}\n");

        var feature = (await CollectAsync(CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Attributes.Count.Should().Be(columns);
        feature.Attributes[Column(columns - 1)].Should().Be($"v,\"{columns - 1}\"");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_CsvGeometryOverVertexLimit_IsARejectedRowWithItsOtherValues()
    {
        using var stream = Utf8($"name,wkt\nlong,\"{LineWkt(VertexLimit + 1)}\"\nshort,\"{LineWkt(3)}\"\n");

        var features = await CollectAsync(CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None));

        features.Should().HaveCount(2);
        var rejected = features[0].Should().BeOfType<RejectedSourceRow>().Subject;
        rejected.Reason.Should().Contain("100,001").And.Contain("100,000");
        rejected.Attributes["name"].Should().Be("long");
        features[1].Geometry!.NumPoints.Should().Be(3);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_WktGeometryOverVertexLimit_IsARejectedRow()
    {
        using var stream = Utf8($"{LineWkt(VertexLimit + 1)}\n{LineWkt(VertexLimit)}\n");

        var features = await CollectAsync(WktFormatReader.ReadStreamingAsync(stream, CancellationToken.None));

        features.Should().HaveCount(2);
        features[0].Should().BeOfType<RejectedSourceRow>().Which.Reason.Should().Contain("100,001").And.Contain("100,000");
        features[1].Geometry!.NumPoints.Should().Be(VertexLimit);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_KmlPlacemarkOverVertexLimit_IsUnreadable()
    {
        const int lines = 11;
        var line = $"<LineString><coordinates>{string.Join(' ', Enumerable.Repeat("1,2", 10_000))}</coordinates></LineString>";
        using var stream = Utf8(Kml($"<MultiGeometry>{string.Concat(Enumerable.Repeat(line, lines))}</MultiGeometry>") );

        var feature = (await CollectAsync(KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("100,000");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_LargeKmlPlacemark_KeepsEveryVertex()
    {
        const int lines = 9;
        var line = $"<LineString><coordinates>{string.Join(' ', Enumerable.Repeat("1,2", 10_000))}</coordinates></LineString>";
        using var stream = Utf8(Kml($"<MultiGeometry>{string.Concat(Enumerable.Repeat(line, lines))}</MultiGeometry>"));

        var feature = (await CollectAsync(KmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry!.NumPoints.Should().Be(90_000);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GmlFeatureOverVertexLimit_IsUnreadable()
    {
        using var stream = Utf8(Gml(lines: 11));

        var feature = (await CollectAsync(GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("100,000");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_LargeGmlFeature_KeepsEveryVertex()
    {
        using var stream = Utf8(Gml(lines: 9));

        var feature = (await CollectAsync(GmlFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry!.NumPoints.Should().Be(90_000);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GpxTrackOverVertexLimit_IsUnreadable()
    {
        using var stream = Utf8(Gpx(points: VertexLimit + 1));

        var feature = (await CollectAsync(GpxFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Should().BeOfType<UnreadableSourceFeature>().Which.Reason.Should().Contain("100,000");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GpxTrackAtVertexLimit_IsRead()
    {
        using var stream = Utf8(Gpx(points: VertexLimit));

        var feature = (await CollectAsync(GpxFormatReader.ReadStreamingAsync(stream, CancellationToken.None))).Should().ContainSingle().Subject;

        feature.Geometry!.NumPoints.Should().Be(VertexLimit);
    }

    [UnitTest]
    public async Task Publish_FeatureOverAttributeLimit_IsRefused()
    {
        var publish = () => CollectAsync(new ImportColumnNames().Publish(OneFeature(20_001)));

        await publish.Should().ThrowAsync<InvalidDataException>().WithMessage("*20,001 attributes*10,000*");
    }

    [UnitTest]
    public async Task Publish_ManyNamesWithTheSameStem_GivesEachItsOwnColumn()
    {
        const int attributes = 9_000;
        var elapsed = Stopwatch.StartNew();

        var feature = (await CollectAsync(new ImportColumnNames().Publish(OneFeature(attributes)))).Should().ContainSingle().Subject;

        elapsed.Elapsed.Should().BeLessThan(_linearTimeAllowance);
        feature.Attributes.GetNames().Should().OnlyHaveUniqueItems().And.HaveCount(attributes);
    }

    [UnitTest]
    public void Write_DecimalLongerThanItsPrecision_IsRefusedWithoutFormattingIt()
    {
        var digits = new byte[8 * 1024 * 1024];
        digits[0] = 0x7f;
        var writer = new GeoParquetNestedScalarWriter(DecimalElement(precision: 38));
        var elapsed = Stopwatch.StartNew();

        var write = () => WriteDecimal(writer, digits);

        write.Should().Throw<InvalidDataException>().WithMessage("*does not fit its declared precision*");
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [UnitTheory]
    [InlineData(new byte[] { 0x00, 0x00, 0x00, 0x7b }, "1.23")]
    [InlineData(new byte[] { 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x85 }, "-1.23")]
    public void Write_DecimalPaddedWithSignBytes_IsWritten(byte[] digits, string expected)
        => WriteDecimal(new GeoParquetNestedScalarWriter(DecimalElement(precision: 5)), digits).Should().Be(expected);

    [UnitTest]
    public void ReadGeometry_GeodatabasePolygonWithManyParts_AssignsEveryHole()
    {
        const int bands = 490;
        const int rows = 10;
        var blob = DiagonalBands.GeodatabaseBlob(bands);
        var reader = new GdbGeometryReader(new GeometryFactory(), new GdbGeometryDef { XYScale = 1, ZScale = 1, MScale = 1 });
        var elapsed = Stopwatch.StartNew();

        var geometries = Enumerable.Range(0, rows).Select(_ => reader.ReadGeometry(blob)).ToList();

        elapsed.Elapsed.Should().BeLessThan(_linearTimeAllowance);
        DiagonalBands.AssertEachBandHasItsHole(geometries[^1], bands);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GeoServicesPolygonWithManyRings_AssignsEveryHole()
    {
        const int bands = 490;
        const int rows = 10;
        using var stream = Utf8(DiagonalBands.GeoServicesJson(bands, rows));
        var elapsed = Stopwatch.StartNew();

        var features = await CollectAsync(GeoServicesJsonFormatReader.ReadStreamingAsync(stream, CancellationToken.None));

        elapsed.Elapsed.Should().BeLessThan(_linearTimeAllowance);
        DiagonalBands.AssertEachBandHasItsHole(features.Should().HaveCount(rows).And.Subject.Last().Geometry, bands);
    }

    private static Parquet.Meta.SchemaElement DecimalElement(int precision) => new()
    {
        Name = "amount",
        Type = Parquet.Meta.Type.BYTE_ARRAY,
        ConvertedType = Parquet.Meta.ConvertedType.DECIMAL,
        Precision = precision,
        Scale = 2,
    };

    private static string WriteDecimal(GeoParquetNestedScalarWriter writer, byte[] digits)
    {
        using var output = new MemoryStream();
        using (var json = new System.Text.Json.Utf8JsonWriter(output))
        {
            writer.Write(json, new[] { digits }, 0);
        }

        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static async IAsyncEnumerable<IFeature> OneFeature(int attributeCount)
    {
        await Task.CompletedTask;
        var attributes = new AttributesTable();
        for (var index = 0; index < attributeCount; index++)
        {
            // Each name differs only in characters that a column name replaces by the same underscores.
            attributes.Add("a" + string.Concat(Convert.ToString(index, 2).PadLeft(15, '0').Select(bit => bit == '0' ? '-' : ' ')) + "b", index);
        }

        yield return new Feature(new Point(1, 2), attributes);
    }

    private static string Column(int index) => $"c{index.ToString(CultureInfo.InvariantCulture)}";

    private static string LineCoordinates(int positions) => string.Join(',', Enumerable.Repeat("[0,0]", positions));

    private static string LineWkt(int vertices) => $"LINESTRING ({string.Join(',', Enumerable.Repeat("1 2", vertices))})";

    private static string FeatureCollection(string coordinates)
        => $$$"""{"type":"FeatureCollection","features":[{"type":"Feature","properties":{},"geometry":{"type":"LineString","coordinates":[{{{coordinates}}}]}}]}""";

    private static string Kml(string geometry)
        => $"<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Document><Placemark><name>a</name>{geometry}</Placemark></Document></kml>";

    private static string Gml(int lines)
    {
        var line = $"<gml:lineStringMember><gml:LineString><gml:posList>{string.Join(' ', Enumerable.Repeat("1 2", 10_000))}</gml:posList></gml:LineString></gml:lineStringMember>";
        return "<gml:FeatureCollection xmlns:gml=\"http://www.opengis.net/gml\"><gml:featureMember><road><geometry><gml:MultiLineString srsName=\"EPSG:3857\">"
            + string.Concat(Enumerable.Repeat(line, lines))
            + "</gml:MultiLineString></geometry></road></gml:featureMember></gml:FeatureCollection>";
    }

    private static string Gpx(int points)
        => "<gpx xmlns=\"http://www.topografix.com/GPX/1/1\" version=\"1.1\"><trk><trkseg>"
            + string.Concat(Enumerable.Repeat("<trkpt lat=\"1\" lon=\"2\"/>", points))
            + "</trkseg></trk></gpx>";

    private static MemoryStream Utf8(string text) => new(Encoding.UTF8.GetBytes(text));

    private static Task<List<IFeature>> ReadGeoJsonAsync(Stream stream) => CollectAsync(new StreamingGeoJsonReader().ReadFeaturesAsync(stream));

    private static async Task<List<IFeature>> CollectAsync(IAsyncEnumerable<IFeature> source)
    {
        var features = new List<IFeature>();
        await foreach (var feature in source)
        {
            features.Add(feature);
        }

        return features;
    }

    private sealed class ReadCountingStream(byte[] content) : MemoryStream(content)
    {
        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
