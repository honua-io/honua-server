// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.SqlServer.Tests;

public class SqlServerFeatureQueryBuilderTests
{
    private const int TestLayerId = 7;

    private static readonly IReadOnlyList<string> _attributeColumns = ["name", "area", "category"];

    private static SqlServerLayerMapping BuildMapping(
        SqlServerGeometryColumnType columnType = SqlServerGeometryColumnType.Geometry,
        string? schema = "dbo",
        int? srid = 4326,
        string primaryKeyColumn = "objectid")
    {
        var providerOptions = new Dictionary<string, string>
        {
            [SqlServerProviderOptions.GeometryType] = columnType == SqlServerGeometryColumnType.Geography ? "geography" : "geometry"
        };

        var storage = new LayerStorageMapping(
            TableName: "parcels",
            SchemaName: schema,
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: primaryKeyColumn,
            GeometryColumn: "shape",
            StorageSrid: srid,
            ProviderOptions: providerOptions);

        return SqlServerLayerMapping.FromStorage(TestLayerId, storage);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_TextSearch_BindsLiteralTermsInProviderDialect()
    {
        const string term = "Harbor%_'\\";
        var query = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["name", "category"],
                [new FeatureSearchTerm[] { new(term, false), new("closed", true) }]),
            Limit = 2,
            Offset = 1
        };
        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);
        Assert.Contains("CHARINDEX(", result.Sql, StringComparison.Ordinal);
        Assert.Contains(" OR ", result.Sql, StringComparison.Ordinal);
        Assert.Contains("NOT ", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(term, result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ILIKE", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("attributes->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(term, result.WhereParameters[0]);
        Assert.Equal(term, result.WhereParameters[1]);
        Assert.Equal("closed", result.WhereParameters[2]);
        Assert.Equal("closed", result.WhereParameters[3]);
    }
    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DefaultQuery_ProjectsKeyAndGeometryAndAttributes()
    {
        var mapping = BuildMapping();

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), _attributeColumns);

        Assert.Contains("[objectid] AS [__objectid]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[shape].STAsBinary() AS [__geometry]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[name]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[area]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[category]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM [dbo].[parcels]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("WHERE 1=1", result.Sql, StringComparison.Ordinal);
        Assert.Empty(result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ExcludeAttributes_OmitsAttributeColumns()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { ExcludeAttributes = true };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.DoesNotContain("[name]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[area]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[category]", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_EmptyOutFields_OmitsAttributeColumns()
    {
        var mapping = BuildMapping();

        var defaults = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), _attributeColumns);
        Assert.Contains("[name]", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("[area]", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("[category]", defaults.Sql, StringComparison.Ordinal);

        var unset = SqlServerFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutFields = default(ImmutableArray<string>) }, _attributeColumns);
        Assert.Contains("[name]", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("[area]", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("[category]", unset.Sql, StringComparison.Ordinal);

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutFields = ImmutableArray<string>.Empty }, _attributeColumns);

        Assert.DoesNotContain("[name]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[area]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[category]", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OutFields_LimitsProjection()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { OutFields = ImmutableArray.Create("name", "area") };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[name]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[area]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[category]", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_PaginationWithoutOrderBy_FallsBackToPrimaryKeyOrder()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Limit = 25, Offset = 50 };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("ORDER BY [objectid]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("(SELECT 1)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("OFFSET @p0 ROWS", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FETCH NEXT @p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
        Assert.Equal(50, result.WhereParameters[0]);
        Assert.Equal(25, result.WhereParameters[1]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OrderByCustom_UsesProvidedColumnsWithStablePaging()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("name"), OrderByClause.Asc("area")),
            Limit = 10
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("ORDER BY [name] DESC, [area] ASC, [objectid] ASC OFFSET", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("(SELECT 1)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FETCH NEXT @p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void PagedQueries_RepeatedSortColumn_OrderOnceThenBreakTiesByMappedKey()
    {
        var mapping = BuildMapping(primaryKeyColumn: "parcel_id");
        var query = new FeatureQuery
        {
            OrderBy = [OrderByClause.Desc("name"), OrderByClause.Asc("NAME")],
            Limit = 1
        };

        var features = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);
        var ids = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns);

        const string expected = "ORDER BY [name] DESC, [parcel_id] ASC OFFSET";
        Assert.Contains(expected, features.Sql, StringComparison.Ordinal);
        Assert.Contains(expected, ids.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OrderByPrimaryKey_DoesNotDuplicateTiebreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("objectid")),
            Limit = 10
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("ORDER BY [objectid] DESC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[objectid] DESC, [objectid]", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OrderByWithoutPaging_OmitsPrimaryKeyTiebreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("name"))
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("ORDER BY [name] ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[objectid] ASC", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_Distinct_ProjectsAttributeTuplesAndOrdersThemWhenPaging()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("name"),
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("name")),
            Limit = 10
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT DISTINCT 0 AS [__objectid], CAST(NULL AS varbinary(max)) AS [__geometry], [name]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY [name] DESC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY [objectid]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FETCH NEXT @p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_Distinct_CountsProjectedTuples()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("category")
        };

        var result = SqlServerFeatureQueryBuilder.BuildCountQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT COUNT_BIG(*) FROM (SELECT DISTINCT [category] FROM [dbo].[parcels] WHERE 1=1) AS distinct_values", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("eo:cloud_cover")]
    [InlineData("owner.name")]
    [InlineData("cloud-cover")]
    public void BuildSelectQuery_OrderByExtendedFieldName_QuotesSingleIdentifier(string fieldName)
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc(fieldName))
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, [fieldName]);

        Assert.Contains($"ORDER BY [{fieldName}] ASC", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name;DROP")]
    [InlineData("owner name")]
    [InlineData("name/name")]
    public void BuildSelectQuery_OrderByUnsafeFieldName_Throws(string fieldName)
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc(fieldName))
        };

        Assert.Throws<ArgumentException>(() =>
            SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereWithLiteralAndNullCheck_ProducesParameterizedSql()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Where = "name = 'Alpha' AND category IS NOT NULL" };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[name] = @p0", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[category] IS NOT NULL", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
        Assert.Equal("Alpha", result.WhereParameters[0]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_StacCandidateInWhere_UsesTsqlParameters()
    {
        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(), new FeatureQuery { Where = "stac_id IN ('first', 'second')" }, ["stac_id"]);

        Assert.Contains("[stac_id] IN (@p0, @p1)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { "first", "second" }, result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SRV_DB_008_WhereAndSqlFilterFailsClosed()
    {
        // SqlFilter can contain additional object-id or temporal constraints that are not in
        // Where. Ignoring it would silently broaden the query, so the provider must fail closed.
        var mapping = BuildMapping();
        var postgresStyledFragment = new SqlFragment(
            "(attributes->>'name') = @p0",
            new object?[] { "Bravo" });
        var query = new FeatureQuery
        {
            Where = "name = 'Alpha'",
            SqlFilter = postgresStyledFragment
        };

        var exception = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

        Assert.Contains("cannot safely combine", exception.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_SRV_DB_008_NoOpWhereWithObjectIdInListUsesPrimaryKey()
    {
        // FeatureServer folds objectIds into SqlFilter when the OID field is not literally
        // objectid, and it strips where=1=1 before translation. The Postgres column name is
        // not the SQL Server primary key; the parameter values are the requested ids.
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var query = new FeatureQuery
        {
            Where = "1=1",
            SqlFilter = new SqlFragment("attributes->>'id' IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var select = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);
        var count = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query);
        var objectIds = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query);
        var extent = SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query);

        AssertObjectIdParameters(select, "[id] IN (@p0, @p1)");
        AssertObjectIdParameters(count, "[id] IN (@p0, @p1)");
        AssertObjectIdParameters(objectIds, "[id] IN (@p0, @p1)");
        AssertObjectIdParameters(extent, "[id] IN (@p0, @p1)");
    }

    [UnitTest]
    public void BuildSelectQuery_SRV_DB_008_ParenthesizedNoOpWhereStillLiftsObjectIds()
    {
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var query = new FeatureQuery
        {
            Where = "(1 = 1)",
            SqlFilter = new SqlFragment("\"objectid\" IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        AssertObjectIdParameters(result, "[id] IN (@p0, @p1)");
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_AttributeInListWithNoOpWhere_DoesNotLiftIntoObjectIds()
    {
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var query = new FeatureQuery
        {
            Where = "1=1",
            SqlFilter = new SqlFragment("population IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var select = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        var count = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query));

        Assert.Contains("cannot safely combine", select.Message, StringComparison.Ordinal);
        Assert.Contains("cannot safely combine", count.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_SqlFilterOnlyAttributeInList_DoesNotLiftIntoObjectIds()
    {
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("population IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var select = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        var objectIds = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query));

        Assert.Contains("not executable", select.Message, StringComparison.Ordinal);
        Assert.Contains("not executable", objectIds.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_ObjectIdNotIn_DoesNotLift()
    {
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"objectid\" NOT IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var select = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

        Assert.Contains("not executable", select.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_JsonPopulationIn_DoesNotLift()
    {
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var fragment = new SqlFragment("attributes->>'population' IN (@p0, @p1)", new object?[] { 7L, 9L });
        var blank = new FeatureQuery { SqlFilter = fragment };
        var noOp = new FeatureQuery { Where = "1=1", SqlFilter = fragment };

        var select = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, blank, _attributeColumns));
        var combined = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, noOp, _attributeColumns));

        Assert.Contains("not executable", select.Message, StringComparison.Ordinal);
        Assert.Contains("cannot safely combine", combined.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_QuotedObjectIdInWithBlankWhere_Lifts()
    {
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"objectid\" IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var select = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);
        var count = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query);
        var objectIds = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query);
        var extent = SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query);

        AssertObjectIdParameters(select, "[id] IN (@p0, @p1)");
        AssertObjectIdParameters(count, "[id] IN (@p0, @p1)");
        AssertObjectIdParameters(objectIds, "[id] IN (@p0, @p1)");
        AssertObjectIdParameters(extent, "[id] IN (@p0, @p1)");
    }

    [UnitTest]
    public void BuildSelectQuery_SRV_DB_008_NoOpWhereWithTimeSqlFilterFailsClosed()
    {
        var query = new FeatureQuery
        {
            Where = "1=1",
            SqlFilter = new SqlFragment(
                "(\"attributes\"->>'observed_at')::timestamptz >= @p0",
                new object?[] { "2024-01-01T00:00:00Z" })
        };

        var select = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(primaryKeyColumn: "id"), query, _attributeColumns));
        var count = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildCountQuery(BuildMapping(primaryKeyColumn: "id"), query));

        Assert.Contains("cannot safely combine", select.Message, StringComparison.Ordinal);
        Assert.Contains("cannot safely combine", count.Message, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_SRV_DB_008_ProvedWhereTranslationIsReparsed()
    {
        var translation = new SqlFragment("(attributes->>'name') = @p0", new object?[] { "Alpha" });
        var query = SqlServerFeatureQueryBuilder.NormalizeConstraints(
            new FeatureQuery
            {
                Where = "name = 'Alpha'",
                SqlFilter = translation
            },
            translation,
            translationProved: true);

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("[name] = @p0", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("attributes", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { "Alpha" }, result.WhereParameters);
    }

    [UnitTest]
    public void BuildSelectQuery_SRV_DB_008_ProvedWhereAndObjectIdsKeepsBoth()
    {
        var whereTranslation = new SqlFragment("(attributes->>'name') = @p0", new object?[] { "Alpha" });
        var combined = new SqlFragment(
            "((attributes->>'name') = @p0 AND \"objectid\" IN (@p1, @p2))",
            new object?[] { "Alpha", 7L, 9L });
        var query = SqlServerFeatureQueryBuilder.NormalizeConstraints(
            new FeatureQuery
            {
                Where = "name = 'Alpha'",
                SqlFilter = combined
            },
            whereTranslation,
            translationProved: true);

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(primaryKeyColumn: "id"), query, _attributeColumns);

        Assert.Contains("[name] = @p0", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[id] IN (@p1, @p2)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("attributes", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { "Alpha", 7L, 9L }, result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SqlFilterOnlyWithoutWhere_Throws()
    {
        // The shared ISqlFilterTranslator pipeline emits Postgres-flavored SQL (JSONB ->>,
        // ::casts, ST_* functions). Passing that fragment to the SQL Server provider would
        // produce an opaque SqlException at runtime. The builder rejects it eagerly with a
        // clear diagnostic so callers route through FeatureQuery.Where instead.
        var mapping = BuildMapping();
        var fragment = new SqlFragment("[name] = @p0", new object?[] { "Charlie" });
        var query = new FeatureQuery { SqlFilter = fragment };

        var ex = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

        Assert.Contains("SqlFilter", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ObjectIdsFilter_GeneratesInClause()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { ObjectIds = ImmutableArray.Create(1L, 2L, 3L) };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[objectid] IN (@p0, @p1, @p2)", result.Sql, StringComparison.Ordinal);
        Assert.Equal(3, result.WhereParameters.Count);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ObjectIdsBeyondTwoThousand_UsesOneOpenJsonParameter()
    {
        var mapping = BuildMapping();
        var ids = new long[2_001];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = i + 1L;
        }

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(
            mapping,
            new FeatureQuery { ObjectIds = ids.ToImmutableArray() },
            _attributeColumns);

        Assert.Contains("OPENJSON(@p0)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("@p1", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
        Assert.StartsWith("[1,", (string)result.WhereParameters[0], StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_AttributesOnly_SkipsGeometryConversionAndKeepsSpatialPredicate()
    {
        var query = new FeatureQuery
        {
            ExcludeGeometry = true,
            IncludeNullGeometry = true,
            SpatialFilter = SpatialFilter.Create([0x01], SpatialRelationship.Intersects, srid: 4326)
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.DoesNotContain(".STAsBinary()", result.Sql, StringComparison.Ordinal);
        Assert.Contains("CAST(NULL AS varbinary(max)) AS [__geometry]", result.Sql, StringComparison.Ordinal);
        Assert.Contains(" AND ([shape].STIntersects(geometry::STGeomFromWKB(@p0, 4326)) = 1 OR [shape] IS NULL)", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_IntersectsFilter_UsesGeometryStaticConstructor()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01, 0x02, 0x03], SpatialRelationship.Intersects, srid: 4326)
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[shape].STIntersects(geometry::STGeomFromWKB(@p0, 4326)) = 1", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, result.WhereParameters[0]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildSelectQuery_GeoServicesEwkb_BindsIsoFlavoredPlainWkbWithZmPreserved(bool geography)
    {
        var mapping = BuildMapping(geography ? SqlServerGeometryColumnType.Geography : SqlServerGeometryColumnType.Geometry);
        var ewkb = CreateEwkbPointZm();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: 4326)
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        var boundWkb = Assert.IsType<byte[]>(Assert.Single(result.WhereParameters));
        var typeWord = BinaryPrimitives.ReadUInt32LittleEndian(boundWkb.AsSpan(1, sizeof(uint)));
        // The bound WKB must carry no embedded SRID (no high SRID bit, and no separate SRID
        // word) and must be in the ISO/OGC type-code flavor STGeomFromWKB expects for Z/M
        // (3001 = PointZM), not Honua's canonical PostGIS-style EWKB high-bit flavor
        // (0xC0000001) the input carried.
        Assert.Equal(0u, typeWord & 0x20000000u);
        Assert.Equal(3001u, typeWord);
        Assert.Equal(ewkb.AsSpan(9).ToArray(), boundWkb.AsSpan(5).ToArray());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData(4326)]
    public void BuildSelectQuery_MismatchedEmbeddedSrid_RejectsRelabeling(int? filterSrid)
    {
        var ewkb = CreateEwkbPointZm();
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(5), 3857u);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: filterSrid)
        };

        var error = Assert.Throws<NotSupportedException>(() =>
            SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns));

        Assert.Contains("3857", error.Message, StringComparison.Ordinal);
        Assert.Contains("4326", error.Message, StringComparison.Ordinal);
    }

    private static byte[] CreateEwkbPointZm()
    {
        var ewkb = new byte[1 + sizeof(uint) + sizeof(uint) + (4 * sizeof(double))];
        ewkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1), 0xE0000001u);
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(5), 4326u);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(9), -1.25);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(17), 2.75);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(25), 3.5);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(33), 4.25);
        return ewkb;
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithinFilter_UsesFeatureColumnAsReceiver()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01], SpatialRelationship.Within, srid: 4326)
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[shape].STContains(geometry::STGeomFromWKB(@p0, 4326)) = 1", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ContainsFilter_UsesFeatureColumnAsReceiver()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01], SpatialRelationship.Contains, srid: 4326)
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[shape].STWithin(geometry::STGeomFromWKB(@p0, 4326)) = 1", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_GeographyEnvelopeIntersects_Throws()
    {
        var mapping = BuildMapping(SqlServerGeometryColumnType.Geography);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0xFF], SpatialRelationship.EnvelopeIntersects, srid: 4326)
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

        Assert.Contains("EnvelopeIntersects", ex.Message, StringComparison.Ordinal);
        Assert.Contains("geography", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_GeographyIntersects_UsesGeographyStaticConstructor()
    {
        var mapping = BuildMapping(SqlServerGeometryColumnType.Geography);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0xFF], SpatialRelationship.Intersects, srid: 4326)
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("geography::STGeomFromWKB", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[shape].STIntersects(geography::STGeomFromWKB(@p0, 4326)) = 1", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DistanceFilter_NotSupported_Throws()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([0x01], 1000, srid: 4326)
        };

        Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_ProducesCountBigSelect()
    {
        var mapping = BuildMapping();

        var result = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, new FeatureQuery());

        Assert.Contains("SELECT COUNT_BIG(*)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM [dbo].[parcels]", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_UsesEnvelopeAggregate()
    {
        var mapping = BuildMapping();

        var result = SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query: null);

        Assert.Contains("geometry::EnvelopeAggregate([shape])", result.Sql, StringComparison.Ordinal);
        Assert.Contains("envelope.STPointN(1).STX AS [min_x]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("envelope.STPointN(3).STY AS [max_y]", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_GeographyMapping_UsesPlanarGeometryEnvelopeAggregate()
    {
        var mapping = BuildMapping(SqlServerGeometryColumnType.Geography);

        var result = SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query: null);

        Assert.Contains("geometry::EnvelopeAggregate(geometry::STGeomFromWKB([shape].STAsBinary(), 4326))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("envelope.STPointN(1).STX AS [min_x]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("envelope.STPointN(1).STY AS [min_y]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("envelope.STPointN(3).STX AS [max_x]", result.Sql, StringComparison.Ordinal);
        Assert.Contains("envelope.STPointN(3).STY AS [max_y]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("geography::EnvelopeAggregate", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_DifferentOutputSrid_PreservesFilteredQuery()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery
        {
            OutputSrid = 3857,
            ObjectIds = [7L, 9L],
        };

        var expected = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query with { OutputSrid = null });
        var actual = SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query);

        Assert.Equal(expected.Sql, actual.Sql);
        Assert.NotEmpty(actual.WhereParameters);
        Assert.Equal(expected.WhereParameters, actual.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsQuery_DifferentOutputSrid_PreservesFilteredQuery()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery
        {
            OutputSrid = 3857,
            ObjectIds = [7L, 9L],
        };

        var expected = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query with { OutputSrid = null });
        var actual = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query);

        Assert.Equal(expected.Sql, actual.Sql);
        Assert.NotEmpty(actual.WhereParameters);
        Assert.Equal(expected.WhereParameters, actual.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildGeometryQueries_OutputSridDifferentFromLayer_ThrowsNotSupported()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery { OutputSrid = 3857 };

        var ex = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("Output SRID", ex.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildGeometryQueries_UnknownStorageSrid_RejectsRequestedOutput()
    {
        var mapping = BuildMapping(srid: null);
        var query = new FeatureQuery { OutputSrid = 3857 };

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WebMercatorAlias_UsesStorageCoordinates()
    {
        var mapping = BuildMapping(srid: 3857);
        var query = new FeatureQuery { OutputSrid = 102100 };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[shape].STAsBinary()", result.Sql, StringComparison.Ordinal);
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

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains(FormattableString.Invariant($"STGeomFromWKB(@p0, {storageSrid})"), result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OutputSridMatchingLayer_Succeeds()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery { OutputSrid = 4326 };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("[shape].STAsBinary()", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsQuery_ReturnsOnlyPrimaryKey()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Where = "name = 'Alpha'" };

        var result = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns);

        Assert.StartsWith("SELECT [objectid] AS [__objectid]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("STAsBinary", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("missing_field = 1")]
    [InlineData("missing_field IS NULL")]
    [InlineData("missing_field IN (1, 2)")]
    [InlineData("name = 'x' AND missing_field = 2")]
    public void BuildSelectQuery_WhereReferencesUndeclaredField_ThrowsArgumentException(string whereClause)
    {
        // A column of the backing table that is not published on the layer must not be
        // reachable through WHERE: it would let a caller probe unpublished data, and a typo
        // would only fail at SQL Server as a SqlException (HTTP 500). Mirrors the MySQL guard.
        var query = new FeatureQuery { Where = whereClause };

        var ex = Assert.Throws<ArgumentException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns));

        Assert.Contains($"WHERE field 'missing_field' is not declared on layer {TestLayerId}", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void AllQueryShapes_WhereReferencesUndeclaredField_Throw()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Where = "secret_column = 'x'" };

        Assert.Throws<ArgumentException>(() => SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query, _attributeColumns));
        Assert.Throws<ArgumentException>(() => SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query));
        Assert.Throws<ArgumentException>(() => SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
        Assert.Throws<ArgumentException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereReferencesPrimaryKeyAndGeometry_DoesNotThrow()
    {
        // The primary key and geometry columns come from the storage mapping rather than the
        // attribute list, but they are legitimate WHERE targets.
        var query = new FeatureQuery { Where = "objectid = 42 AND shape IS NOT NULL" };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("[objectid] = @p0", result.Sql, StringComparison.Ordinal);
        Assert.Contains("[shape] IS NOT NULL", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereFieldCaseDiffers_UsesDeclaredSpelling()
    {
        var query = new FeatureQuery { Where = "NAME = 'Alpha'" };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("[name] = @p0", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void OrderBy_UndeclaredField_ThrowsArgumentException()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("secret_column"))
        };

        var ex = Assert.Throws<ArgumentException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains($"ORDER BY field 'secret_column' is not declared on layer {TestLayerId}", ex.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(
            () => SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_InvalidFieldName_RejectsInjection()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Where = "name; DROP TABLE foo = 'bar'" };

        Assert.Throws<ArgumentException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void FromStorage_UnsupportedGeometryType_Throws()
    {
        var providerOptions = new Dictionary<string, string>
        {
            [SqlServerProviderOptions.GeometryType] = "wkt"
        };

        var storage = new LayerStorageMapping(
            TableName: "parcels",
            SchemaName: "dbo",
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "shape",
            StorageSrid: 4326,
            ProviderOptions: providerOptions);

        Assert.Throws<ArgumentException>(() => SqlServerLayerMapping.FromStorage(TestLayerId, storage));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void FromStorage_DefaultsToGeometryAndDboSchema()
    {
        var storage = new LayerStorageMapping(
            TableName: "parcels",
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "shape",
            StorageSrid: 4326);

        var mapping = SqlServerLayerMapping.FromStorage(TestLayerId, storage);

        Assert.Equal(SqlServerGeometryColumnType.Geometry, mapping.GeometryColumnType);
        Assert.Equal("[dbo].[parcels]", mapping.QuotedTableReference);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void FromStorage_RejectsInvalidIdentifier()
    {
        var storage = new LayerStorageMapping(
            TableName: "parcels; DROP TABLE x",
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "shape",
            StorageSrid: 4326);

        Assert.Throws<ArgumentException>(() => SqlServerLayerMapping.FromStorage(TestLayerId, storage));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("parcels", true)]
    [InlineData("parcels\n", false)]
    [InlineData("parcels\r\n", false)]
    public void Identifier_IsValid_RequiresExactMatch(string value, bool expected)
    {
        Assert.Equal(expected, SqlServerIdentifier.IsValid(value));
    }

    // Reject missing SRIDs to prevent silent empty results.
    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SpatialFilter_NullFilterSridAndNullMappingSrid_Throws()
    {
        var mapping = BuildMapping(srid: null);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01, 0x02], SpatialRelationship.Intersects, srid: null)
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

        Assert.Contains("SRID", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("zero rows", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SpatialFilter_NullFilterSridWithMappingSrid_UsesMappingSrid()
    {
        // When the filter carries no SRID but the mapping has a storage SRID, the mapping
        // SRID is used for the geometry constructor — no guard should fire.
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01], SpatialRelationship.Intersects, srid: null)
        };

        // Should NOT throw — mapping SRID resolves the geometry SRID.
        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("STGeomFromWKB(@p0, 4326)", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_TemporalFilter_ThrowsNotSupported()
    {
        // Temporal analytics went GA; providers that cannot translate a temporal
        // predicate must fail loud rather than silently return rows outside the requested
        // window. The SQL Server provider has no T-SQL temporal translation in this slice.
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime
            }
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => SqlServerFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns));
        Assert.Contains("Temporal filters", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void CountObjectIdsAndExtentQueries_TemporalFilter_ThrowNotSupported()
    {
        // The guard must fire on every build path, not just SELECT, so a temporal window
        // can never be silently dropped by count/id/extent envelopes either.
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime
            }
        };
        var mapping = BuildMapping();

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildQueries_EnforcedSqlFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            EnforcedSqlFilter = new SqlFragment("tenant_id = @p0", [42])
        };
        var mapping = BuildMapping();

        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildCountQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => SqlServerFeatureQueryBuilder.BuildExtentQuery(mapping, query));
    }

    [UnitTest]
    public void BuildSelectQuery_TextSearchUndeclaredField_ThrowsAndDeclaredFieldQuotesCanonicalCase()
    {
        var mapping = BuildMapping();
        var undeclaredQuery = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["secret_col"], [new FeatureSearchTerm[] { new("harbor", false) }])
        };

        Assert.Throws<ArgumentException>(() => SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, undeclaredQuery, _attributeColumns));

        var mixedCaseQuery = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["NAME"], [new FeatureSearchTerm[] { new("harbor", false) }])
        };

        var result = SqlServerFeatureQueryBuilder.BuildSelectQuery(mapping, mixedCaseQuery, _attributeColumns);
        Assert.Contains("[name]", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[NAME]", result.Sql, StringComparison.Ordinal);
    }

    private static void AssertObjectIdParameters(ParameterizedQuery result, string inClause)
    {
        Assert.Contains(inClause, result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { 7L, 9L }, result.WhereParameters);
    }
}
