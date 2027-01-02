// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class FeatureQueryBuilderAnalyticsTests
{
    [Fact]
    public void BuildDensityQuery_WithWeightField_UsesNullIfForEmptyJsonbStrings()
    {
        var queryBuilder = CreateQueryBuilder();
        var densityQuery = new DensityQuery
        {
            Mode = DensityBinningMode.HexGrid,
            CellSizeMeters = 500d,
            WeightField = "mass",
            MaxInputFeatures = 100,
            MaxCells = 100
        };

        var result = queryBuilder.BuildDensityQuery(
            layerId: 1,
            new FeatureQuery { SpatialReferenceSrid = 3857 },
            densityQuery);

        result.Sql.Should().Contain("NULLIF((attributes->>'mass')::text, '')::numeric AS weight");
    }
}
