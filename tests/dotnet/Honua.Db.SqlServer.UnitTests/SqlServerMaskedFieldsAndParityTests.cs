// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.SqlServer.Features.FeatureStore.Services;

namespace Honua.Db.SqlServer.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SqlServerMaskedFieldsAndParityTests
{
    private static readonly IReadOnlyList<string> _attributeColumns = ["name", "category", "secret"];

    private static SqlServerLayerMapping BuildMapping(SqlServerGeometryColumnType type = SqlServerGeometryColumnType.Geometry)
        => SqlServerLayerMapping.FromStorage(
            9,
            new LayerStorageMapping(
                TableName: "parcels",
                SchemaName: "dbo",
                CatalogName: null,
                DatabaseName: null,
                PrimaryKeyColumn: "objectid",
                GeometryColumn: "shape",
                StorageSrid: 4326,
                ProviderOptions: new Dictionary<string, string>
                {
                    [SqlServerProviderOptions.GeometryType] = type == SqlServerGeometryColumnType.Geography ? "geography" : "geometry"
                }));

    [Fact]
    public void BuildQueries_EnforcedMaskedFields_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ["secret"]
        };
        var mapping = BuildMapping();

        var ex = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("EnforcedMaskedFields", ex.Message, StringComparison.Ordinal);

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
    }

    [Fact]
    public void BuildSelectQuery_EmptyEnforcedMaskedFields_IsAllowed()
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ImmutableArray<string>.Empty
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT [objectid]", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExtentQuery_HandlesSinglePointAndCollinearTwoPointEnvelopes()
    {
        var result = SqlServerFeatureQueryBuilder.BuildExtentQuery(BuildMapping(), query: null);

        Assert.Contains("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STX WHEN 2 THEN IIF(envelope.STPointN(1).STX <= envelope.STPointN(2).STX", result.Sql, StringComparison.Ordinal);
        Assert.Contains("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STY WHEN 2 THEN IIF(envelope.STPointN(1).STY <= envelope.STPointN(2).STY", result.Sql, StringComparison.Ordinal);
        Assert.Contains("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STX WHEN 2 THEN IIF(envelope.STPointN(1).STX >= envelope.STPointN(2).STX", result.Sql, StringComparison.Ordinal);
        Assert.Contains("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STY WHEN 2 THEN IIF(envelope.STPointN(1).STY >= envelope.STPointN(2).STY", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_UnpagedDistinctWithOrderBy_PreservesOrderBy()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("name", "category"),
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("category"))
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT DISTINCT 0 AS [__objectid], CAST(NULL AS varbinary(max)) AS [__geometry], [name], [category]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY [category] DESC, [name] ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("OFFSET", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_UnpagedDistinctWithoutOrderBy_OmitsOrderBy()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("name")
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.DoesNotContain("ORDER BY", result.Sql, StringComparison.Ordinal);
    }
}
