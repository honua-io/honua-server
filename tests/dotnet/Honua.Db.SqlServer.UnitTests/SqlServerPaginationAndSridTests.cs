// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.SqlServer.Features.FeatureStore;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Xunit;

namespace Honua.Db.SqlServer.UnitTests;

public sealed class SqlServerPaginationAndSridTests
{
    private const int TestLayerId = 7;
    private static readonly string[] AttributeColumns = ["name"];

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildGeometryQueries_UnknownStorageSrid_RejectsRequestedOutput()
    {
        var mapping = BuildMapping(srid: null);
        var query = new FeatureQuery { OutputSrid = 3857 };

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, AttributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WebMercatorAlias_UsesStorageCoordinates()
    {
        var mapping = BuildMapping(srid: 3857);
        var query = new FeatureQuery { OutputSrid = 102100 };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, AttributeColumns);

        Assert.Contains("[shape].STAsBinary()", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_AdvertisedSridMismatch_RejectsImplicitOutput()
    {
        var mapping = BuildMapping(srid: 4326, advertisedSrid: 3857);

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), AttributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(3857, 102100)]
    [InlineData(102100, 3857)]
    public void BuildSelectQuery_WebMercatorFilterAlias_UsesExactStoredSrid(int storageSrid, int filterSrid)
    {
        var mapping = BuildMapping(srid: storageSrid);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01], SpatialRelationship.Intersects, srid: filterSrid)
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, AttributeColumns);

        Assert.Contains(FormattableString.Invariant($"STGeomFromWKB(@p0, {storageSrid})"), result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_AntimeridianSplitEnvelopeIntersects_SplitsPredicate()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01], SpatialRelationship.EnvelopeIntersects, srid: 4326) with
            {
                AntimeridianSplit = true
            }
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, AttributeColumns);

        Assert.Contains(
            "[shape].STEnvelope().STIntersects(geometry::STGeomFromWKB(@p0, 4326).STGeometryN(1).STEnvelope()) = 1 OR " +
            "[shape].STEnvelope().STIntersects(geometry::STGeomFromWKB(@p0, 4326).STGeometryN(2).STEnvelope()) = 1",
            result.Sql,
            StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(-1, null)]
    [InlineData(null, -1)]
    [InlineData(-5, 10)]
    public void ValidatePagination_NegativeBounds_ThrowsArgumentOutOfRangeException(int? offset, int? limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlServerFeatureStore.ValidatePagination(offset, limit));
    }

    private static SqlServerLayerMapping BuildMapping(int? srid, int? advertisedSrid = null)
    {
        var storage = new LayerStorageMapping(
            TableName: "parcels",
            SchemaName: "dbo",
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: "id",
            GeometryColumn: "shape",
            StorageSrid: srid,
            ProviderOptions: new Dictionary<string, string>());

        return SqlServerLayerMapping.FromStorage(TestLayerId, storage.ToFeatureStorageMapping(), advertisedSrid);
    }
}
