// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeoJsonWithOneUnclosedRing_ImportsTheRestAndReportsThatFeature()
    {
        const string json = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"first"}},
              {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,1]]]},"properties":{"name":"open"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"name":"last"}}]}
            """;

        var imported = await ImportAsync("geojson_one_bad", "one-bad.geojson", Encoding.UTF8.GetBytes(json));

        imported.Result.FeatureCount.Should().Be(2);
        imported.Result.Warnings.Should().Contain(warning => warning.StartsWith("1 feature(s) could not be read", StringComparison.Ordinal));
        imported.Result.ValidationErrors.Should().ContainSingle(issue =>
            issue.Code == ImportValidationErrorCodes.SourceFeatureUnreadable && issue.FeatureIndex == 1);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeoJsonSingleFeatureRoot_ImportsOneRowWithAWarning()
    {
        const string json = """{"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"only"}}""";

        var imported = await ImportAsync("geojson_single", "single.geojson", Encoding.UTF8.GetBytes(json));

        imported.Result.FeatureCount.Should().Be(1);
        imported.Result.Warnings.Should().Contain(warning => warning.Contains("single GeoJSON Feature", StringComparison.Ordinal));
    }
}
