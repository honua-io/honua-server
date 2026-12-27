// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderNullGeometryTests
{
    [Fact]
    public void BuildSelectQuery_WithSpatialFilterAndIncludeNullGeometry_UsesUnionAllSubquery()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(new byte[] { 1, 2, 3 }, SpatialRelationship.Intersects, 4326),
            IncludeNullGeometry = true
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("UNION ALL")
            .And.Contain("geometry IS NULL")
            .And.NotContain("OR geometry IS NULL");
    }

    [Fact]
    public void BuildCountQuery_WithSpatialFilterAndIncludeNullGeometry_UsesUnionAllSubquery()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(new byte[] { 1, 2, 3 }, SpatialRelationship.Intersects, 4326),
            IncludeNullGeometry = true
        };

        var result = queryBuilder.BuildCountQuery(layerId: 1, query);

        result.Sql.Should().Contain("UNION ALL")
            .And.Contain("geometry IS NULL")
            .And.NotContain("OR geometry IS NULL");
    }

    [Fact]
    public void BuildSelectQuery_VersionedWithIncludeNullGeometry_KeepsOrNullClauseOnOverlay()
    {
        var queryBuilder = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.Create(new byte[] { 1, 2, 3 }, SpatialRelationship.Intersects, 4326),
            IncludeNullGeometry = true,
            VersionContext = new VersionContext { VersionId = Guid.NewGuid() }
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("OR geometry IS NULL").And.NotContain("objectid IN (SELECT objectid");
    }

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());
    }
}
