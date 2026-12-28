// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Oracle.Tests;


public class OracleFeatureQueryBuilderTests
{
    private const int TestLayerId = 7;

    private static readonly IReadOnlyList<string> _attributeColumns = ["name", "area", "category"];

    // Positive SRIDs are stamped with the SDO_GEOMETRY constructor. MAKE_2D is 3D-only,
    // and FROM_WKBGEOMETRY's SRID argument is missing on the supported 12c through 21c floor.
    private const string StampedWkb4326 =
        "(SELECT SDO_GEOMETRY(a.geom.SDO_GTYPE, 4326, a.geom.SDO_POINT, a.geom.SDO_ELEM_INFO, a.geom.SDO_ORDINATES) FROM (SELECT SDO_UTIL.FROM_WKBGEOMETRY(:p0) geom FROM DUAL) a)";

    private static OracleLayerMapping BuildMapping(
        string? schema = "GIS",
        int? srid = 4326,
        string primaryKeyColumn = "OBJECTID")
    {
        var storage = new LayerStorageMapping(
            TableName: "PARCELS",
            SchemaName: schema,
            CatalogName: null,
            DatabaseName: null,
            PrimaryKeyColumn: primaryKeyColumn,
            GeometryColumn: "SHAPE",
            StorageSrid: srid);

        return OracleLayerMapping.FromStorage(TestLayerId, storage);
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
        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);
        Assert.Contains("INSTR(", result.Sql, StringComparison.Ordinal);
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
    public void BuildSelectQuery_AfterFeatureId_ContinuesInKeyOrder()
    {
        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), new FeatureQuery { AfterFeatureId = 41, Limit = 10 }, _attributeColumns);

        Assert.Matches(@"WHERE .* > .* ORDER BY ", result.Sql.ReplaceLineEndings(" "));
        Assert.Contains(41L, result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DefaultQuery_ProjectsKeyAndGeometryAndAttributes()
    {
        var mapping = BuildMapping();

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), _attributeColumns);

        Assert.Contains("\"OBJECTID\" AS \"__objectid\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("SDO_UTIL.TO_WKBGEOMETRY(\"SHAPE\") AS \"__geometry\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("\"name\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("\"area\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("\"category\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM \"GIS\".\"PARCELS\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("WHERE 1=1", result.Sql, StringComparison.Ordinal);
        Assert.Empty(result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_NoSchema_OmitsOwnerQualifier()
    {
        var mapping = BuildMapping(schema: null);

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), _attributeColumns);

        Assert.Contains("FROM \"PARCELS\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("..\"PARCELS\"", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_PaginationWithoutOrderBy_FallsBackToPrimaryKeyOrder()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Limit = 25, Offset = 50 };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("ORDER BY \"OBJECTID\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("OFFSET :p0 ROWS", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FETCH NEXT :p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
        Assert.Equal(50, result.WhereParameters[0]);
        Assert.Equal(25, result.WhereParameters[1]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OrderByCustom_UsesProvidedColumns()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("name"), OrderByClause.Asc("area")),
            Limit = 10
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("ORDER BY \"name\" DESC, \"area\" ASC, \"OBJECTID\" ASC", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FETCH NEXT :p1 ROWS ONLY", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OrderByPrimaryKey_DoesNotDuplicateTiebreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("OBJECTID")),
            Limit = 10
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("ORDER BY \"OBJECTID\" ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"OBJECTID\" ASC, \"OBJECTID\"", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_Distinct_ProjectsAttributeTuplesAndOrdersThemWhenPaging()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("name"),
            Limit = 5
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT DISTINCT 0 AS \"__objectid\", NULL AS \"__geometry\", \"name\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("BLOB", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"name\" ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY \"OBJECTID\"", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_Distinct_CountsProjectedTuples()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("name")
        };

        var result = OracleFeatureQueryBuilder.BuildCountQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("SELECT COUNT(*) FROM (SELECT DISTINCT \"name\" FROM", result.Sql, StringComparison.Ordinal);
        Assert.Contains(") distinct_values", result.Sql, StringComparison.Ordinal);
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

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, [fieldName]);

        Assert.Contains($"ORDER BY \"{fieldName}\" ASC", result.Sql, StringComparison.Ordinal);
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
            OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereWithLiteralAndNullCheck_ProducesParameterizedSql()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Where = "name = 'Alpha' AND category IS NOT NULL" };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("\"name\" = :p0", result.Sql, StringComparison.Ordinal);
        Assert.Contains("\"category\" IS NOT NULL", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
        Assert.Equal("Alpha", result.WhereParameters[0]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereFieldCasingDiffersFromCatalog_UsesPhysicalOracleIdentifier()
    {
        var query = new FeatureQuery { Where = "name = 'Alpha'" };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, ["NAME"]);

        Assert.Contains("\"NAME\" = :p0", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereFieldExactlyMatchesCaseDistinctColumn_PreservesExactIdentifier()
    {
        var query = new FeatureQuery { Where = "name = 'Alpha'" };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, ["NAME", "name"]);

        Assert.Contains("\"name\" = :p0", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"NAME\" = :p0", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_AttributeDifferingFromPrimaryKeyOnlyByCase_PreservesExactIdentifier()
    {
        var query = new FeatureQuery { Where = "id = 'attribute'" };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(primaryKeyColumn: "ID"), query, ["id"]);

        Assert.Contains("\"ID\" AS \"__objectid\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("\"id\" = :p0", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ID\" = :p0", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OutFieldsWithCaseDistinctNames_ProjectsOnlyExactAttributes()
    {
        var query = new FeatureQuery { OutFields = ["ID", "NAME"] };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(primaryKeyColumn: "ID"), query, ["id", "NAME", "name"]);

        Assert.Contains("\"ID\" AS \"__objectid\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains(", \"NAME\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(", \"id\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(", \"name\"", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_EmptyOutFields_OmitsAttributeColumns()
    {
        var mapping = BuildMapping();

        var defaults = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, new FeatureQuery(), _attributeColumns);
        Assert.Contains("\"name\"", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("\"area\"", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("\"category\"", defaults.Sql, StringComparison.Ordinal);

        var unset = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutFields = default(ImmutableArray<string>) }, _attributeColumns);
        Assert.Contains("\"name\"", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("\"area\"", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("\"category\"", unset.Sql, StringComparison.Ordinal);

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(
            mapping, new FeatureQuery { OutFields = ImmutableArray<string>.Empty }, _attributeColumns);

        Assert.DoesNotContain("\"name\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"area\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"category\"", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_AmbiguousCaseDistinctOutField_Throws()
    {
        var query = new FeatureQuery { OutFields = ["Name"] };

        var exception = Assert.Throws<ArgumentException>(() =>
            OracleFeatureQueryBuilder.BuildSelectQuery(
                BuildMapping(), query, ["NAME", "name"]));

        Assert.Contains("ambiguously matches", exception.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereFieldAmbiguouslyMatchesCaseDistinctColumns_FailsClosed()
    {
        var query = new FeatureQuery { Where = "Name = 'Alpha'" };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, ["NAME", "name"]);

        Assert.Contains("\"Name\" = :p0", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_StacCandidateInWhere_UsesOracleParameters()
    {
        var result = OracleFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(), new FeatureQuery { Where = "stac_id IN ('first', 'second')" }, ["stac_id"]);

        Assert.Contains("\"stac_id\" IN (:p0, :p1)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { "first", "second" }, result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ObjectIdsFilter_GeneratesInClause()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { ObjectIds = ImmutableArray.Create(1L, 2L, 3L) };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("\"OBJECTID\" IN (:p0, :p1, :p2)", result.Sql, StringComparison.Ordinal);
        Assert.Equal(3, result.WhereParameters.Count);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_IntersectsFilter_UsesSdoRelateAnyInteract()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01, 0x02, 0x03], SpatialRelationship.Intersects, srid: 4326)
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains($"SDO_RELATE(\"SHAPE\", {StampedWkb4326}, 'mask=ANYINTERACT') = 'TRUE'", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("MAKE_2D", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, result.WhereParameters[0]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithinFilter_UsesContainsCoversEqualMaskWithColumnFirst()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0xAA], SpatialRelationship.Within, srid: 4326)
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        // Oracle Spatial requires the indexed table column first to use MDSYS.SPATIAL_INDEX.
        Assert.Contains($"SDO_RELATE(\"SHAPE\", {StampedWkb4326}, 'mask=CONTAINS+COVERS+EQUAL') = 'TRUE'", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ContainsFilter_UsesInsideCoveredbyEqualMaskWithColumnFirst()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0xBB], SpatialRelationship.Contains, srid: 4326)
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        // Oracle Spatial requires the indexed table column first to use MDSYS.SPATIAL_INDEX.
        Assert.Contains($"SDO_RELATE(\"SHAPE\", {StampedWkb4326}, 'mask=INSIDE+COVEREDBY+EQUAL') = 'TRUE'", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DisjointFilter_NegatesAnyInteract()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0xCC], SpatialRelationship.Disjoint, srid: 4326)
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains($"NOT (SDO_RELATE(\"SHAPE\", {StampedWkb4326}, 'mask=ANYINTERACT') = 'TRUE')", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_EnvelopeIntersects_UsesSdoFilterWithColumnFirst()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0xDD], SpatialRelationship.EnvelopeIntersects, srid: 4326)
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains($"SDO_FILTER(\"SHAPE\", {StampedWkb4326}) = 'TRUE'", result.Sql, StringComparison.Ordinal);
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
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SqlFilterWithoutWhere_ThrowsNotSupported()
    {
        // The shared ISqlFilterTranslator pipeline registers a PostgreSQL translator, so
        // FeatureQuery.SqlFilter carries Postgres-flavored SQL (JSONB ->>, casts, ST_*).
        // Pasting it through to Oracle would emit invalid SQL; the builder must reject it
        // explicitly so callers see the limitation instead of an opaque ORA-* failure.
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"attributes\" ->> 'name' = @p0", new object?[] { "Alpha" })
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

        Assert.Contains("SqlFilter", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Oracle", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_SqlFilterWithoutWhere_ThrowsNotSupported()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"attributes\" ->> 'name' = @p0", new object?[] { "Alpha" })
        };

        Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildCountQuery(mapping, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SRV_DB_008_WhereAndSqlFilterFailsClosed()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            Where = "name = 'Alpha'",
            SqlFilter = new SqlFragment("\"attributes\" ->> 'name' = @p0", new object?[] { "ShouldNotAppear" })
        };

        var exception = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

        Assert.Contains("cannot safely combine", exception.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SRV_DB_008_NoOpWhereWithObjectIdInListUsesPrimaryKey()
    {
        var mapping = BuildMapping(primaryKeyColumn: "id");
        var query = new FeatureQuery
        {
            Where = "1=1",
            SqlFilter = new SqlFragment("attributes->>'id' IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var select = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);
        var count = OracleFeatureQueryBuilder.BuildCountQuery(mapping, query);
        var objectIds = OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query);
        var extent = OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query);

        AssertObjectIdParameters(select, "\"id\" IN (:p0, :p1)");
        AssertObjectIdParameters(count, "\"id\" IN (:p0, :p1)");
        AssertObjectIdParameters(objectIds, "\"id\" IN (:p0, :p1)");
        AssertObjectIdParameters(extent, "\"id\" IN (:p0, :p1)");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SRV_DB_008_ParenthesizedNoOpWhereStillLiftsObjectIds()
    {
        var query = new FeatureQuery
        {
            Where = "( TRUE )",
            SqlFilter = new SqlFragment("\"objectid\" IN (@p0, @p1)", new object?[] { 7L, 9L })
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(primaryKeyColumn: "id"), query, _attributeColumns);

        AssertObjectIdParameters(result, "\"id\" IN (:p0, :p1)");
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
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        var count = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildCountQuery(mapping, query));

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
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        var objectIds = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query));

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
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));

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
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, blank, _attributeColumns));
        var combined = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, noOp, _attributeColumns));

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

        var select = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);
        var count = OracleFeatureQueryBuilder.BuildCountQuery(mapping, query);
        var objectIds = OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query);
        var extent = OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query);

        AssertObjectIdParameters(select, "\"id\" IN (:p0, :p1)");
        AssertObjectIdParameters(count, "\"id\" IN (:p0, :p1)");
        AssertObjectIdParameters(objectIds, "\"id\" IN (:p0, :p1)");
        AssertObjectIdParameters(extent, "\"id\" IN (:p0, :p1)");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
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
            () => OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(primaryKeyColumn: "id"), query, _attributeColumns));
        var extent = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildExtentQuery(BuildMapping(primaryKeyColumn: "id"), query));

        Assert.Contains("cannot safely combine", select.Message, StringComparison.Ordinal);
        Assert.Contains("cannot safely combine", extent.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SRV_DB_008_ProvedWhereTranslationIsReparsed()
    {
        var translation = new SqlFragment("\"attributes\" ->> 'name' = @p0", new object?[] { "Alpha" });
        var query = OracleFeatureQueryBuilder.NormalizeConstraints(
            new FeatureQuery
            {
                Where = "name = 'Alpha'",
                SqlFilter = translation
            },
            translation,
            translationProved: true);

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Contains("\"name\" = :p0", result.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { "Alpha" }, result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SRV_DB_008_ProvedWhereAndObjectIdsKeepsBoth()
    {
        var whereTranslation = new SqlFragment("\"attributes\" ->> 'name' = @p0", new object?[] { "Alpha" });
        var combined = new SqlFragment(
            "(\"attributes\" ->> 'name' = @p0 AND \"objectid\" IN (@p1, @p2))",
            new object?[] { "Alpha", 7L, 9L });
        var query = OracleFeatureQueryBuilder.NormalizeConstraints(
            new FeatureQuery
            {
                Where = "NAME = 'Alpha'",
                SqlFilter = combined
            },
            whereTranslation,
            translationProved: true);

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(
            BuildMapping(primaryKeyColumn: "id"), query, _attributeColumns);

        Assert.Contains("\"id\" IN (:p1, :p2)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { "Alpha", 7L, 9L }, result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_SRV_DB_010_EwkbIsNormalizedAndSridAssigned()
    {
        // Little-endian EWKB Point(12.5, 41.9), with the SRID flag and embedded EPSG:4326.
        var ewkb = new byte[25];
        ewkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1), 0x20000001);
        BinaryPrimitives.WriteInt32LittleEndian(ewkb.AsSpan(5), 4326);
        BinaryPrimitives.WriteInt64LittleEndian(ewkb.AsSpan(9), BitConverter.DoubleToInt64Bits(12.5));
        BinaryPrimitives.WriteInt64LittleEndian(ewkb.AsSpan(17), BitConverter.DoubleToInt64Bits(41.9));
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: 4326)
        };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        var normalized = Assert.IsType<byte[]>(Assert.Single(result.WhereParameters));
        Assert.Equal(21, normalized.Length);
        Assert.Equal(1U, BinaryPrimitives.ReadUInt32LittleEndian(normalized.AsSpan(1)));
        Assert.Contains(StampedWkb4326, result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("MAKE_2D", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("FROM_WKBGEOMETRY(:p0,", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_ProducesCountSelect()
    {
        var mapping = BuildMapping();

        var result = OracleFeatureQueryBuilder.BuildCountQuery(mapping, new FeatureQuery());

        Assert.Contains("SELECT COUNT(*)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM \"GIS\".\"PARCELS\"", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_UsesSdoAggrMbrAnd3DSafeMbrOrdinateAccessors()
    {
        var mapping = BuildMapping();

        var result = OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query: null);

        Assert.Contains("SDO_AGGR_MBR(\"SHAPE\") AS mbr", result.Sql, StringComparison.Ordinal);
        Assert.Contains("SDO_GEOM.SDO_MIN_MBR_ORDINATE(mbr, 1) AS \"min_x\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("SDO_GEOM.SDO_MIN_MBR_ORDINATE(mbr, 2) AS \"min_y\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("SDO_GEOM.SDO_MAX_MBR_ORDINATE(mbr, 1) AS \"max_x\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("SDO_GEOM.SDO_MAX_MBR_ORDINATE(mbr, 2) AS \"max_y\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("SDO_ORDINATES(3)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("SDO_ORDINATES(4)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM \"GIS\".\"PARCELS\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("WHERE \"SHAPE\" IS NOT NULL", result.Sql, StringComparison.Ordinal);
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

        var expected = OracleFeatureQueryBuilder.BuildCountQuery(mapping, query with { OutputSrid = null });
        var actual = OracleFeatureQueryBuilder.BuildCountQuery(mapping, query);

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

        var expected = OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query with { OutputSrid = null });
        var actual = OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query);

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
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Contains("Output SRID", ex.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OutputSridMatchingLayer_Succeeds()
    {
        var mapping = BuildMapping(srid: 4326);
        var query = new FeatureQuery { OutputSrid = 4326 };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns);

        Assert.Contains("SDO_UTIL.TO_WKBGEOMETRY(\"SHAPE\")", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsQuery_ReturnsOnlyPrimaryKey()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Where = "name = 'Alpha'" };

        var result = OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query);

        Assert.StartsWith("SELECT \"OBJECTID\" AS \"__objectid\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("TO_WKBGEOMETRY", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_InvalidFieldName_RejectsInjection()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery { Where = "name; DROP TABLE foo = 'bar'" };

        Assert.Throws<ArgumentException>(
            () => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void FromStorage_RejectsInvalidIdentifier()
    {
        var storage = new LayerStorageMapping(
            TableName: "PARCELS; DROP TABLE x",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: 4326);

        Assert.Throws<ArgumentException>(() => OracleLayerMapping.FromStorage(TestLayerId, storage));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("PARCELS", true)]
    [InlineData("PARCELS\n", false)]
    [InlineData("PARCELS\r\n", false)]
    public void Identifier_IsValid_RequiresExactMatch(string value, bool expected)
    {
        Assert.Equal(expected, OracleIdentifier.IsValid(value));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void FromStorage_DefaultsToNoSchema()
    {
        var storage = new LayerStorageMapping(
            TableName: "PARCELS",
            PrimaryKeyColumn: "OBJECTID",
            GeometryColumn: "SHAPE",
            StorageSrid: 4326);

        var mapping = OracleLayerMapping.FromStorage(TestLayerId, storage);

        Assert.Null(mapping.SchemaName);
        Assert.Equal("\"PARCELS\"", mapping.QuotedTableReference);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_TemporalFilter_ThrowsNotSupported()
    {
        // Temporal analytics went GA; providers that cannot translate a temporal
        // predicate must fail loud rather than silently return rows outside the requested
        // window. The Oracle provider has no temporal translation in this slice.
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime
            }
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns));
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

        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildCountQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query));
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

        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, _attributeColumns));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildCountQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildObjectIdsQuery(mapping, query));
        Assert.Throws<NotSupportedException>(() => OracleFeatureQueryBuilder.BuildExtentQuery(mapping, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_MoreThan1000ObjectIds_ChunksIntoOrJoinedInLists()
    {
        var ids = Enumerable.Range(1, 2_050).Select(static i => (long)i).ToImmutableArray();
        var query = new FeatureQuery { ObjectIds = ids };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Equal(2_050, result.WhereParameters.Count);
        Assert.Contains("AND (\"OBJECTID\" IN (:p0, ", result.Sql, StringComparison.Ordinal);
        Assert.Contains(") OR \"OBJECTID\" IN (:p1000, ", result.Sql, StringComparison.Ordinal);
        Assert.Contains(") OR \"OBJECTID\" IN (:p2000, ", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(":p999, :p1000", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_WhereInListOver1000Values_ChunksIntoOrJoinedInLists()
    {
        var values = string.Join(", ", Enumerable.Range(1, 2_050));
        var query = new FeatureQuery { Where = $"area IN ({values})" };

        var result = OracleFeatureQueryBuilder.BuildSelectQuery(BuildMapping(), query, _attributeColumns);

        Assert.Equal(2_050, result.WhereParameters.Count);
        Assert.Contains("(\"area\" IN (:p0, ", result.Sql, StringComparison.Ordinal);
        Assert.Contains(") OR \"area\" IN (:p1000, ", result.Sql, StringComparison.Ordinal);
        Assert.Contains(") OR \"area\" IN (:p2000, ", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(":p999, :p1000", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_PagedWithCallerOrderBy_AppendsPrimaryKeyTiebreaker()
    {
        var mapping = BuildMapping();
        var pagedQuery = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("name")],
            Limit = 10,
            Offset = 5
        };

        var paged = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, pagedQuery, _attributeColumns);
        Assert.Contains("ORDER BY \"name\" ASC, \"OBJECTID\" ASC OFFSET", paged.Sql, StringComparison.Ordinal);

        var withPk = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("name"), OrderByClause.Desc("objectid")],
            Limit = 10
        };
        var withPkResult = OracleFeatureQueryBuilder.BuildSelectQuery(mapping, withPk, _attributeColumns);
        Assert.Contains("ORDER BY \"name\" ASC, \"OBJECTID\" DESC OFFSET", withPkResult.Sql, StringComparison.Ordinal);
    }

    private static void AssertObjectIdParameters(ParameterizedQuery result, string inClause)
    {
        Assert.Contains(inClause, result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { 7L, 9L }, result.WhereParameters);
    }
}
