// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class CsvPreviewTests
{
    [Fact]
    public async Task PreviewFileAsync_CsvWithLongitudeLatitudeColumns_AssumesWgs84LikeTheImport()
    {
        var csv = """
            id,name,longitude,latitude,category
            1,San Francisco,-122.4194,37.7749,city
            2,Oakland,-122.2711,37.8044,city
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var service = CreateService();

        var preview = await service.PreviewFileAsync(stream, "sample.csv");

        preview.Format.Should().Be(SupportedFileFormat.Csv);
        preview.DetectedSrid.Should().BeNull();
        preview.CoordinateSystem!.RequiresSourceOverride.Should().BeFalse();
        preview.CoordinateSystem.DetectionMethod.Should().Be("assumed");
        preview.CoordinateSystem.EffectiveSourceSrid.Should().Be(4326);
        preview.Warnings.Should().Contain(warning => warning.Contains("WGS 84", StringComparison.Ordinal));
        preview.CoordinateSystem.SourceCrsDeclared.Should().BeFalse();
        preview.TotalFeatureCount.Should().Be(2);
        preview.SampleProperties.Should().ContainKey("name");
        preview.SampleProperties["name"].Should().Be("San Francisco");
    }

    [Fact]
    public async Task PreviewFileAsync_CsvWithWktGeometryColumn_ReturnsPreviewMetadata()
    {
        var csv = """
            id,name,wkt
            1,Test Feature,POINT(-122.4194 37.7749)
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var service = CreateService();

        var preview = await service.PreviewFileAsync(stream, "sample.csv");

        preview.Format.Should().Be(SupportedFileFormat.Csv);
        preview.TotalFeatureCount.Should().Be(1);
        preview.SampleProperties.Should().ContainKey("name");
        preview.SampleProperties["name"].Should().Be("Test Feature");
    }

    [Theory]
    [InlineData(';')]
    [InlineData('\t')]
    [InlineData('|')]
    public async Task PreviewFileAsync_CsvWithDetectedDelimiter_ReturnsPreviewMetadata(char delimiter)
    {
        var separator = delimiter == '\t' ? "\t" : delimiter.ToString();
        var csv = string.Join(
            Environment.NewLine,
            $"id{separator}name{separator}longitude{separator}latitude{separator}category",
            $"1{separator}San Francisco{separator}-122.4194{separator}37.7749{separator}city",
            $"2{separator}\"Half Moon Bay{separator} CA\"{separator}-122.4286{separator}37.4636{separator}town");

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var service = CreateService();

        var preview = await service.PreviewFileAsync(stream, "sample.csv");

        preview.Format.Should().Be(SupportedFileFormat.Csv);
        preview.DetectedSrid.Should().BeNull();
        preview.CoordinateSystem!.RequiresSourceOverride.Should().BeFalse();
        preview.CoordinateSystem.DetectionMethod.Should().Be("assumed");
        preview.CoordinateSystem.EffectiveSourceSrid.Should().Be(4326);
        preview.Warnings.Should().Contain(warning => warning.Contains("WGS 84", StringComparison.Ordinal));
        preview.CoordinateSystem.SourceCrsDeclared.Should().BeFalse();
        preview.TotalFeatureCount.Should().Be(2);
        preview.SampleProperties.Should().ContainKey("name");
        preview.SampleProperties["name"].Should().Be("San Francisco");
    }

    [Fact]
    public async Task PreviewFileAsync_CsvWithEwktSrid_DetectsEmbeddedSridInsteadOf4326()
    {
        // A PostGIS CSV export declares the CRS on the geometry. Detection must
        // not replace that SRID with the geographic default.
        var csv = """
            id,geom
            1,SRID=3857;POINT(-13627361 4544761)
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var service = CreateService();

        var preview = await service.PreviewFileAsync(stream, "webmercator.csv");

        preview.Format.Should().Be(SupportedFileFormat.Csv);
        preview.DetectedSrid.Should().Be(3857);
        preview.TotalFeatureCount.Should().Be(1);
    }

    [Fact]
    public async Task PreviewFileAsync_SeekableCsvWithUnusedEwktColumnAndMappedCoordinates_IgnoresEwktSrid()
    {
        var csv = """
            id,geom,lon,lat
            1,SRID=3857;POINT(-13627361 4544761),-157.8,21.3
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var service = CreateService();
        var request = new FilePreviewRequest(stream, "mapped.csv")
        {
            CsvOptions = new CsvImportOptions { LongitudeColumn = "lon", LatitudeColumn = "lat" }
        };

        var preview = await service.PreviewFileAsync(request);

        preview.Format.Should().Be(SupportedFileFormat.Csv);
        preview.DetectedSrid.Should().BeNull();
        preview.CoordinateSystem!.EffectiveSourceSrid.Should().Be(4326);
        preview.CoordinateSystem.DetectionMethod.Should().Be("assumed");
        preview.CoordinateSystem.SourceCrsDeclared.Should().BeFalse();
    }

    [Theory]
    [InlineData(SupportedFileFormat.Csv, null, 3857, false)]
    [InlineData(SupportedFileFormat.Csv, null, 0, true)]
    [InlineData(SupportedFileFormat.Csv, 4326, 3857, true)]
    [InlineData(SupportedFileFormat.FileGdb, null, 0, true)]
    [InlineData(SupportedFileFormat.GeoJson, null, 4326, true)]
    public void ShouldApplyDetectedSourceSrid_PreservesCsvEmbeddedSridOnly(
        SupportedFileFormat format,
        int? requestedSourceSrid,
        int featureSrid,
        bool apply)
    {
        StreamingFileImportService.ShouldApplyDetectedSourceSrid(format, requestedSourceSrid, featureSrid)
            .Should().Be(apply);
    }

    [Fact]
    public async Task ReadStreamingAsync_CsvWithExcessivelyLargeRecord_ThrowsInvalidOperationException()
    {
        // Create a CSV with an unbalanced quote that would cause unbounded memory allocation
        // This simulates a malicious CSV designed to exhaust memory
        var csvBuilder = new StringBuilder();
        csvBuilder.AppendLine("id,name,description");
        csvBuilder.Append("1,Test,\"This is a very long field that never closes the quote");

        // Add enough data to exceed the 10MB limit
        var largeData = new string('x', 5 * 1024 * 1024); // 5MB of data
        csvBuilder.AppendLine(largeData);
        csvBuilder.AppendLine(largeData); // Another 5MB, total > 10MB
        csvBuilder.AppendLine("more data to push over the limit");

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csvBuilder.ToString()));

        // The streaming reader should throw before consuming all available memory
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
            {
                // Should not reach here due to the memory limit
            }
        });

        exception.Message.Should().Contain("CSV record exceeds maximum size limit");
        exception.Message.Should().Contain("10,485,760 bytes");
    }

    [Fact]
    public async Task ReadStreamingAsync_CsvWithVeryLongHeader_DoesNotStackOverflow()
    {
        var longHeader = new string('x', 8 * 1024);
        var csv = string.Join(
            Environment.NewLine,
            $"{longHeader},longitude,latitude",
            "value,-122.4194,37.7749");

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var features = new List<IFeature>();
        await foreach (var feature in CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            features.Add(feature);
        }

        features.Should().ContainSingle();
        features[0].Attributes.Exists(longHeader).Should().BeTrue();
        features[0].Attributes[longHeader].Should().Be("value");
    }

    [Fact]
    public async Task PreviewFileAsync_CsvWithRowsTheImportRejects_SamplesAndCountsOnlyImportableRows()
    {
        var csv = """
            name,lat,lon
            Blank coords,,
            Extra cols,21.32,-157.87,unexpected
            Kahala,21.27,-157.77
            """;

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var preview = await CreateService().PreviewFileAsync(stream, "messy.csv");

        preview.TotalFeatureCount.Should().Be(1);
        preview.SampleProperties["name"].Should().Be("Kahala");
    }

    private static IFileImportService CreateService() =>
        PreviewImportServiceFactory.Create();

}
