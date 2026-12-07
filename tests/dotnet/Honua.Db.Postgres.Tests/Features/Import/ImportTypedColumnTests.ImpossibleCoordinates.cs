// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CoordinatesOutsideTheGeographicRange_RejectOnlyThoseRows()
    {
        const string csv = "name,lon,lat\nA,200,45\nB,-157.8,21.3\nC,-150,-91\nD,-181,10\n";

        var imported = await TryImportAsync(new ImportSource("impossible", "far.csv", Encoding.UTF8.GetBytes(csv)));

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(1);
        (await ReadPointsAsync(imported)).Should().Equal((-157.8, 21.3));
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_EwktSridContradictingTheSourceSrid_RejectsThatRow()
    {
        const string csv = "name,wkt\nA,SRID=4326;POINT (-157.8 21.3)\nB,SRID=3857;POINT (-17566000 2430000)\n";

        var imported = await TryImportAsync(new ImportSource("mixed_srid", "mixed.csv", Encoding.UTF8.GetBytes(csv)));

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(1);
        (await ReadPointsAsync(imported)).Should().Equal((-157.8, 21.3));
    }
}
