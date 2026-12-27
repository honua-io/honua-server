// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Oracle.Features.FeatureStore.Services;

namespace Honua.Db.Oracle.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OracleMaskedFieldsAndParityTests
{
    private static readonly IReadOnlyList<string> _attributeColumns = ["NAME", "CATEGORY", "SECRET"];

    private static OracleLayerMapping BuildMapping()
        => OracleLayerMapping.FromStorage(
            7,
            new LayerStorageMapping(
                TableName: "PARCELS",
                SchemaName: "GIS",
                CatalogName: null,
                DatabaseName: null,
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: "SHAPE",
                StorageSrid: 4326));

    [Fact]
    public void BuildQueries_EnforcedMaskedFields_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ["SECRET"]
        };
        var mapping = BuildMapping();

        var ex = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("EnforcedMaskedFields", ex.Message, StringComparison.Ordinal);

        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
    }

    [Fact]
    public void BuildSelectQuery_EmptyEnforcedMaskedFields_IsAllowed()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ImmutableArray<string>.Empty
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT \"OBJECTID\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_UnpagedDistinctWithOrderBy_PreservesOrderBy()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("NAME", "CATEGORY"),
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("CATEGORY"))
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT DISTINCT 0 AS \"__objectid\", NULL AS \"__geometry\", \"NAME\", \"CATEGORY\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"CATEGORY\" DESC, \"NAME\" ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("OFFSET", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_UnpagedDistinctWithoutOrderBy_OmitsOrderBy()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("NAME")
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.DoesNotContain("ORDER BY", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void WrapException_TimeoutAndNestedTimeout_ReturnsTimeoutException()
    {
        var direct = OracleFeatureDataAccess.WrapException(7, "select", new TimeoutException("timed out"));
        var nested = OracleFeatureDataAccess.WrapException(
            7,
            "count",
            new FakeDbException("driver error", new TimeoutException("socket timeout")));
        var nonTimeout = OracleFeatureDataAccess.WrapException(
            7,
            "extent",
            new FakeDbException("ORA-00942"));

        Assert.IsType<TimeoutException>(direct);
        Assert.IsType<TimeoutException>(nested);
        Assert.IsType<InvalidOperationException>(nonTimeout);
    }

    private sealed class FakeDbException : DbException
    {
        public FakeDbException(string message) : base(message)
        {
        }

        public FakeDbException(string message, Exception inner) : base(message, inner)
        {
        }
    }
}
