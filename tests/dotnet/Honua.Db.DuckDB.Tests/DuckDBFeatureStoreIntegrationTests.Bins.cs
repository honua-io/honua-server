// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.DuckDB.Tests;

public partial class DuckDBFeatureStoreIntegrationTests
{
    [Fact]
    public async Task QueryStatisticsAsync_SumOverBigIntColumn_ReturnsInt64()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "id",
                OutStatisticFieldName = "id_total"
            })
        };

        var row = Assert.Single(await _store.QueryStatisticsAsync(LayerId, query));

        Assert.Equal(55L, Assert.IsType<long>(row["id_total"]));
    }
}
