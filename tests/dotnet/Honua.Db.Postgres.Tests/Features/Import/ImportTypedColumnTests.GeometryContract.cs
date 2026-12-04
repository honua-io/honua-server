// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const string OnePolygon = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},"properties":{"name":"poly"}}]}
        """;

    [IntegrationTheory]
    [InlineData(ImportLoadMode.Append)]
    [InlineData(ImportLoadMode.Replace)]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_PolygonsIntoPointDataset_RefusesWithGeometryKindsNamed(ImportLoadMode mode)
    {
        var target = await CreateAppendTargetAsync("geometry_contract", "places.geojson", WholeNumberPopulation);

        var loaded = await target.LoadAsync(mode, "poly.geojson", OnePolygon);

        loaded.Success.Should().BeFalse();
        loaded.ErrorMessage.Should().Contain("the file holds polygons, but the dataset holds points")
            .And.NotContain("SQL state");
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("2");
    }
}
