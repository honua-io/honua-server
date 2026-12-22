// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GpxWaypointsWithUnreadableLatLon_CountsAndReportsEachFailedRow()
    {
        const string gpx = """
            <?xml version="1.0"?><gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1">
            <wpt lat="abc" lon="def"><name>text</name></wpt><wpt lat="21,3" lon="-157,8"><name>comma</name></wpt>
            <wpt lat="21.3" lon="-157.8"><name>ok</name></wpt></gpx>
            """;

        var imported = await ImportAsync("gpx_unreadable", "points.gpx", Encoding.UTF8.GetBytes(gpx));

        imported.Result.FeatureCount.Should().Be(1);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith("2 feature(s) could not be read", StringComparison.Ordinal));
        imported.Result.ValidationErrors
            .Where(issue => issue.Code == ImportValidationErrorCodes.SourceFeatureUnreadable)
            .Select(issue => issue.FeatureIndex).Should().Equal(0, 1);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_FatalParseErrorAfterUnreadableFeature_KeepsTheSkippedFeatureReport()
    {
        const string gpx = """
            <?xml version="1.0"?><gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1">
            <wpt lat="abc" lon="def"><name>text</name></wpt><wpt lat="21.3" lon="-157.8"><name>ok</name></wpt>
            <wpt lat="21.4" lon="-157.9"><name>cut
            """;

        var imported = await TryImportAsync(new ImportSource("gpx_truncated", "points.gpx", Encoding.UTF8.GetBytes(gpx)) { TargetSrid = 4326 });

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorMessage.Should().StartWith("The file is not valid XML");
        imported.Result.ErrorCode.Should().Be(ImportFailureCodes.SourceUnreadable);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith("1 feature(s) could not be read", StringComparison.Ordinal));
        imported.Result.ValidationErrors
            .Where(issue => issue.Code == ImportValidationErrorCodes.SourceFeatureUnreadable)
            .Select(issue => issue.FeatureIndex).Should().Equal(0);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeoJsonCutOffPartWay_GivesABackgroundJobTheReason()
    {
        var cutOff = """{"type":"FeatureCollection","features":[{"type":"""u8.ToArray();

        var imported = await TryImportAsync(new ImportSource("geojson_cut_off", "sidewalks.geojson", cutOff) { TargetSrid = 4326 });

        BackgroundImportFailure.From(imported.Result).Message.Should().Be("GeoJSON document is not valid JSON.");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_SelfIntersectingShapefilePolygon_IsRepairedAndReported()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var bowTie = factory.CreatePolygon([new(0, 0), new(0, 10), new(4, 0), new(4, 4), new(0, 0)]);
        var zip = CreateShapefileZip([new Feature(bowTie, new AttributesTable { { "name", "bowtie" } })]);

        var imported = await ImportAsync("shp_bowtie", "bowtie.zip", zip);

        imported.Result.RepairedGeometryCount.Should().Be(1);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith("1 feature(s) had invalid geometry that was repaired", StringComparison.Ordinal)
            && warning.Contains("holes were cut from the area they lie in", StringComparison.Ordinal));
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ST_Area(geometry) FROM \"{imported.Schema}\".\"{imported.Table}\"";
        var area = Convert.ToDouble(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        area.Should().BeApproximately(116.0 / 7, 1e-6);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CsvRowsWithoutCoordinatesOrWithExtraValues_AreRejectedAndListed()
    {
        const string csv = "\uFEFF" + """
            name,lat,lon,opened,visits
            "Kapiolani, Park",21.27,-157.82,2020-01-05,1200
            Ala Moana,21.29,-157.85,not-a-date,950
            Blank coords,,,2019-03-01,10
            Out of range,95.0,-157.8,2021-07-07,5
            Typed wrong,21.31,-157.86,2018-02-02,many
            Extra cols,21.32,-157.87,2017-01-01,7,unexpected
            Kahala,21.27,-157.77,2016-06-06,300
            """;
        var store = Substitute.For<IImportReportStore>();
        var recorder = new ImportReportRecorder(store, "report", NullLogger.Instance);

        var imported = await TryImportAsync(new ImportSource("csv_messy", "messy.csv", Encoding.UTF8.GetBytes(csv)) { TargetSrid = 4326, RowRecorder = recorder });
        await recorder.FlushAsync(CancellationToken.None);

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        var rejected = store.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<ImportReportRowBatch>())
            .SelectMany(batch => batch.Rows)
            .Where(row => row.IsRejected)
            .ToList();
        rejected.Select(row => (row.SourceRow, row.Category)).Should().Equal(
            (2, ImportRowCategories.TypeMismatch),
            (3, ImportRowCategories.MissingRequired),
            (4, ImportRowCategories.CoordinateOutOfRange),
            (5, ImportRowCategories.TypeMismatch),
            (6, ImportRowCategories.UnreadableRow));
        rejected[1].Reason.Should().Be("The row has no location: its lat and lon cells are empty.");
        rejected[1].SourcePropertiesJson.Should().Contain("Blank coords");
        rejected[4].Reason.Should().Be("The row has 6 values but the header has 5 columns, so its values cannot be matched to columns.");
        rejected[4].SourcePropertiesJson.Should().Contain("Extra cols");
        recorder.Rejected.Should().Be(5);
        imported.Result.FeatureCount.Should().Be(2);
    }
}
