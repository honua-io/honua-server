// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderKnnTests
{
    [Theory]
    [InlineData(4326)]
    [InlineData(26904)]
    public void BuildSelectQuery_Knn_OrdersEqualDistancesByObjectId(int srid)
    {
        var stringBuilderPool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = srid,
            SpatialFilter = SpatialFilter.CreateKnnFilter(new byte[] { 1, 2, 3 }, count: 5, srid: srid)
        };

        var result = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor()).BuildSelectQuery(layerId: 1, query);

        result.Sql[result.Sql.LastIndexOf(" ORDER BY ", StringComparison.Ordinal)..].Should().MatchRegex(", objectid( LIMIT| OFFSET|$)");
    }

    [Fact]
    public void BuildSelectQuery_WithGeographicNonWgs84Knn_UsesGuardedIndexProbeAndExactGeodesicOrdering()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4269,
            SpatialFilter = SpatialFilter.CreateKnnFilter(new byte[] { 1, 2, 3 }, count: 5, srid: 4269)
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("__honua_is_large");
        result.Sql.Should().Contain("ST_DWithin(");
        result.Sql.Should().Contain("ST_Transform(");
        result.Sql.Should().Contain("::geography");
        result.Sql[result.Sql.LastIndexOf(" ORDER BY ", StringComparison.Ordinal)..]
            .Should().StartWith(" ORDER BY ST_Distance(")
            .And.MatchRegex(", objectid( LIMIT| OFFSET|$)");
    }

    [Fact]
    public void BuildSelectQuery_WithUnlistedGeographic4xxxKnn_UsesGuardedIndexProbeAndExactGeodesicOrdering()
    {
        // EPSG:4674 (SIRGAS 2000) is a geographic degree CRS but is not on the curated
        // allowlist. Planar degree KNN (the <-> operator) would produce meaningless distances, so
        // the 4000-4999 safety net must route it through the same geodesic path as 4326.
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);

        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4674,
            SpatialFilter = SpatialFilter.CreateKnnFilter(new byte[] { 1, 2, 3 }, count: 5, srid: 4674)
        };

        var result = queryBuilder.BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("__honua_is_large");
        result.Sql.Should().Contain("ST_DWithin(");
        result.Sql.Should().Contain("ST_Transform(");
        result.Sql.Should().Contain("::geography");
        result.Sql[result.Sql.LastIndexOf(" ORDER BY ", StringComparison.Ordinal)..]
            .Should().StartWith(" ORDER BY ST_Distance(")
            .And.MatchRegex(", objectid( LIMIT| OFFSET|$)");
    }

    [Fact]
    public void BuildSelectQuery_WithGeographicKnnAndOffset_IncludesOffsetInProbeFetchCount()
    {
        var stringBuilderPool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            Limit = 10,
            Offset = 5,
            SpatialFilter = SpatialFilter.CreateKnnFilter(new byte[] { 1, 2, 3 }, count: 20, srid: 4326)
        };

        var result = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor()).BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("FETCH FIRST ($3::bigint + $4) ROWS WITH TIES");
        result.Sql.Should().Contain("(ST_Transform(geometry, 4326))::geography");
    }

    [Fact]
    public void BuildSelectQuery_WithUnboundedGeographicKnn_SkipsIndexProbe()
    {
        var stringBuilderPool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = new SpatialFilter
            {
                Geometry = [1, 2, 3],
                SpatialRelationship = SpatialRelationship.NearestNeighbor,
                Srid = 4326
            }
        };

        var result = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor()).BuildSelectQuery(layerId: 1, query);

        result.Sql.Should().Contain("ORDER BY ST_Distance(");
        result.Sql.Should().NotContain("<->");
        result.Sql.Should().NotContain("__honua_is_large");
    }
}
