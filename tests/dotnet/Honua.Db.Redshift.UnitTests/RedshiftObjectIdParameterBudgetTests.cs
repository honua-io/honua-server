// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Redshift.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Redshift.Tests;

[Trait("Tier", "Fast")]
public sealed class RedshiftObjectIdParameterBudgetTests
{
    private static RedshiftLayerMapping CreateMapping()
        => RedshiftLayerMapping.FromStorage(1, new LayerStorageMapping(
            TableName: "parcels",
            SchemaName: "public",
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "geom",
            StorageSrid: 4326));

    [UnitTest]
    public void BuildSelectQuery_WhereAndObjectIdsExceedParameterBudget_ThrowsNotSupportedException()
    {
        var whereParts = Enumerable.Range(0, 10).Select(i => $"name = 'v{i}'");
        var ids = Enumerable.Range(1, 29_995).Select(i => (long)i).ToImmutableArray();
        var query = new FeatureQuery
        {
            Where = string.Join(" AND ", whereParts),
            ObjectIds = ids,
        };

        Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(CreateMapping(), query, ["name"]));
    }
}
