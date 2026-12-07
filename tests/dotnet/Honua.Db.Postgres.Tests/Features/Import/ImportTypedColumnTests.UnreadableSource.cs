// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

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
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith("1 feature(s) could not be read", StringComparison.Ordinal));
        imported.Result.ValidationErrors
            .Where(issue => issue.Code == ImportValidationErrorCodes.SourceFeatureUnreadable)
            .Select(issue => issue.FeatureIndex).Should().Equal(0);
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
}
