// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    private const string CrossingAndLongEdgeGeoJson = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "id": "pacific-hole",
              "properties": { "name": "pacific" },
              "geometry": {
                "type": "Polygon",
                "coordinates": [
                  [[170, 0], [-170, 0], [-170, 10], [170, 10], [170, 0]],
                  [[172, 2], [178, 2], [178, 8], [172, 8], [172, 2]]
                ]
              }
            },
            {
              "type": "Feature",
              "id": "long-line",
              "properties": { "name": "longline" },
              "geometry": {
                "type": "LineString",
                "coordinates": [[-120, 0], [120, 0]]
              }
            },
            {
              "type": "Feature",
              "id": "normal",
              "properties": { "name": "normal" },
              "geometry": {
                "type": "Polygon",
                "coordinates": [[[10, 0], [20, 0], [20, 10], [10, 10], [10, 0]]]
              }
            }
          ]
        }
        """;

    private const string InlandPolygonGeoJson = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "id": "inland",
              "properties": { "name": "inland" },
              "geometry": {
                "type": "Polygon",
                "coordinates": [[[10, 0], [20, 0], [20, 10], [10, 10], [10, 0]]]
              }
            }
          ]
        }
        """;

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    public async Task ImportFile_AntimeridianCrossingShapes_ValidatedAfterCutAndCountedInReport()
    {
        var report = await RunImportAsync(new ImportReportUpload("antimeridian.geojson", CrossingAndLongEdgeGeoJson, NewTable()));

        report.GetProperty("outcome").GetString().Should().Be(ImportReportOutcomes.Succeeded, report.ToString());
        report.GetProperty("rowsRead").GetInt32().Should().Be(3);
        report.GetProperty("rowsStored").GetInt32().Should().Be(3);
        report.GetProperty("rowsRejected").GetInt32().Should().Be(0);
        report.GetProperty("rowsRepaired").GetInt32().Should().Be(0);
        report.GetProperty("categories").GetProperty(ImportRowCategories.AntimeridianSplit).GetInt32().Should().Be(2);
        report.GetProperty("warnings").EnumerateArray().Select(static w => w.GetString())
            .Should().Contain(w => w != null && w.Contains("2 feature(s)", StringComparison.Ordinal) && w.Contains("180°", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    public async Task ImportFile_NonCrossingShape_RecordsNoAntimeridianSplitOrWarning()
    {
        var report = await RunImportAsync(new ImportReportUpload("inland.geojson", InlandPolygonGeoJson, NewTable()));

        report.GetProperty("outcome").GetString().Should().Be(ImportReportOutcomes.Succeeded, report.ToString());
        report.GetProperty("rowsStored").GetInt32().Should().Be(1);
        report.GetProperty("categories").TryGetProperty(ImportRowCategories.AntimeridianSplit, out _).Should().BeFalse();
        report.GetProperty("warnings").EnumerateArray().Select(static w => w.GetString())
            .Should().NotContain(w => w != null && w.Contains("180°", StringComparison.Ordinal));
    }
}
