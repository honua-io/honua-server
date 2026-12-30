// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Redshift.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Redshift.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class RedshiftFeatureQueryBuilderTests
{
    private const int LayerId = 1;
    private static readonly string[] _attributes = ["name", "area", "type"];

    private static RedshiftLayerMapping Mapping(
        RedshiftGeometryColumnType geometryType = RedshiftGeometryColumnType.Geometry,
        string? geometryColumn = "geom",
        int? srid = 4326)
        => new()
        {
            LayerId = LayerId,
            TableName = "parcels",
            SchemaName = "honua",
            GeometryColumn = geometryColumn,
            PrimaryKeyColumn = "id",
            Srid = srid,
            GeometryColumnType = geometryType
        };

    [Fact]
    public void BuildSelectQuery_TextSearch_BindsLiteralTermsInProviderDialect()
    {
        const string term = "Harbor%_'\\";
        var query = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["name", "type"],
                [new FeatureSearchTerm[] { new(term, false), new("closed", true) }]),
            Limit = 2,
            Offset = 1
        };
        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);
        Assert.Contains("STRPOS(", result.Sql, StringComparison.Ordinal);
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
    [Fact]
    public void BuildSelectQuery_AfterFeatureId_ContinuesInKeyOrder()
    {
        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), new FeatureQuery { AfterFeatureId = 41, Limit = 10 }, _attributes);

        Assert.Matches(@"WHERE .* > .* ORDER BY ", result.Sql.ReplaceLineEndings(" "));
        Assert.Contains(41L, result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_DefaultQuery_QuotesIdentifiersAndProjectsAttributes()
    {
        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), new FeatureQuery(), _attributes);

        Assert.Contains("SELECT \"id\" AS \"__objectid\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_AsBinary(\"geom\") AS \"__geometry\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("\"name\", \"area\", \"type\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM \"honua\".\"parcels\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("WHERE 1=1", result.Sql, StringComparison.Ordinal);
        Assert.Empty(result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_NoGeometryColumn_SelectsNullGeometry()
    {
        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(geometryColumn: null), new FeatureQuery(), _attributes);

        Assert.Contains("CAST(NULL AS VARBYTE) AS \"__geometry\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_GeographyColumn_EmitsDirectStAsBinary()
    {
        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(geometryType: RedshiftGeometryColumnType.Geography), new FeatureQuery(), _attributes);

        Assert.Contains("ST_AsBinary(\"geom\") AS \"__geometry\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_GeomFromWKB", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithOutFields_OnlyProjectsRequestedColumns()
    {
        var query = new FeatureQuery { OutFields = ImmutableArray.Create("name", "area") };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("\"name\", \"area\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_ExcludeAttributes_OmitsAttributeColumns()
    {
        var query = new FeatureQuery { ExcludeAttributes = true };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.DoesNotContain("\"name\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"area\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_EmptyOutFields_OmitsAttributeColumns()
    {
        var defaults = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), new FeatureQuery(), _attributes);
        Assert.Contains("\"name\"", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("\"area\"", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("\"type\"", defaults.Sql, StringComparison.Ordinal);

        var unset = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(), new FeatureQuery { OutFields = default(ImmutableArray<string>) }, _attributes);
        Assert.Contains("\"name\"", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("\"area\"", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("\"type\"", unset.Sql, StringComparison.Ordinal);

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(), new FeatureQuery { OutFields = ImmutableArray<string>.Empty }, _attributes);

        Assert.DoesNotContain("\"name\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"area\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithPagination_GeneratesLimitThenOffset()
    {
        var query = new FeatureQuery { Limit = 10, Offset = 20 };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("LIMIT @p0", result.Sql, StringComparison.Ordinal);
        Assert.Contains("OFFSET @p1", result.Sql, StringComparison.Ordinal);
        Assert.Equal(10, result.WhereParameters[0]);
        Assert.Equal(20, result.WhereParameters[1]);
    }

    [Fact]
    public void BuildSelectQuery_PagedWithoutOrderBy_OrdersByPrimaryKey()
    {
        var query = new FeatureQuery { Limit = 10, Offset = 20 };

        var select = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);
        var objectIds = RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(Mapping(), query, _attributes);

        Assert.Contains("ORDER BY \"id\" LIMIT @p0", select.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"id\" LIMIT @p0", objectIds.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_UnpagedWithoutOrderBy_LeavesRowsUnordered()
    {
        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), new FeatureQuery(), _attributes);

        Assert.DoesNotContain("ORDER BY", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithObjectIds_GeneratesInClause()
    {
        var query = new FeatureQuery { ObjectIds = ImmutableArray.Create(1L, 2L, 3L) };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("\"id\" IN (@p0, @p1, @p2)", result.Sql, StringComparison.Ordinal);
        Assert.Equal(3, result.WhereParameters.Count);
    }

    [Fact]
    public void BuildSelectQuery_WithWhereClause_ParameterizesComparison()
    {
        var query = new FeatureQuery { Where = "type = 'commercial'" };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("AND (\"type\" = @p0)", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
        Assert.Equal("commercial", result.WhereParameters[0]);
    }

    [Fact]
    public void BuildSelectQuery_StacCandidateInWhere_UsesRedshiftParameters()
    {
        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(), new FeatureQuery { Where = "stac_id IN ('first', 'second')" }, ["stac_id"]);

        Assert.Contains("\"stac_id\" IN (@p0, @p1)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { "first", "second" }, result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_WithNullCheck_RendersIsNull()
    {
        var query = new FeatureQuery { Where = "name IS NOT NULL" };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("\"name\" IS NOT NULL", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithSqlFilter_ThrowsNotSupported()
    {
        var fragment = new Honua.Core.Queries.Filters.SqlFragment("\"name\" = @p0", new object?[] { "Acme" });
        var query = new FeatureQuery { SqlFilter = fragment };

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Contains("PostGIS-flavored", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_FeatureServerObjectIdFilter_FiltersByPrimaryKey()
    {
        var query = new FeatureQuery
        {
            SqlFilter = new Honua.Core.Queries.Filters.SqlFragment("\"objectid\" IN (@p0)", new object?[] { 5L }),
            SqlFilterSupplementsWhere = true
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("\"id\" IN (@p0)", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object[] { 5L }, result.WhereParameters.ToArray());
    }

    [Fact]
    public void BuildSelectQuery_SupplementalSqlFilter_DoesNotEmitWhereThatIgnoresIt()
    {
        var query = new FeatureQuery
        {
            Where = "name = 'Acme'",
            SqlFilter = new Honua.Core.Queries.Filters.SqlFragment(
                "(attributes->>'name') = @p0 AND observed_at > @p1",
                new object?[] { "Acme", 1 }),
            SqlFilterSupplementsWhere = true
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Contains("PostGIS-flavored", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WhereWithTranslatedSqlFilter_StillUsesWhere()
    {
        var query = new FeatureQuery
        {
            Where = "type = 'commercial'",
            SqlFilter = new Honua.Core.Queries.Filters.SqlFragment(
                "(attributes->>'type') = @p0",
                new object?[] { "commercial" })
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("AND (\"type\" = @p0)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("start_and_end = 1")]
    [InlineData("and_flag = 1")]
    [InlineData("end_and = 1")]
    public void BuildSelectQuery_UnderscoreIdentifierContainingAnd_ParsesAsSingleField(string whereClause)
    {
        var query = new FeatureQuery { Where = whereClause };
        var fieldName = whereClause.Split(' ')[0];

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, [fieldName]);

        Assert.Contains($"AND (\"{fieldName}\" = @p0)", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_WithIntersectsSpatialFilter_EmitsStIntersects()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x02, 0x03],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326)
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("ST_Intersects(\"geom\", ST_GeomFromWKB(@p0, 4326))", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_WithEnvelopeIntersects_UsesStEnvelope()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01],
                spatialRelationship: SpatialRelationship.EnvelopeIntersects,
                srid: 4326)
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("ST_Intersects(ST_Envelope(\"geom\"), ST_Envelope(ST_GeomFromWKB(@p0, 4326)))", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    // GSR esriSpatialRelWithin/Contains: filter geometry is within/contains the feature, so the
    // filter geometry must be the FIRST operand (ST_Within(filter, feature)). Disjoint is
    // symmetric. Reversing Within/Contains inverts the relationship and returns the wrong
    // (empty) set.
    [InlineData(SpatialRelationship.Within, "ST_Within(ST_GeomFromWKB(@p0, 4326), \"geom\")")]
    [InlineData(SpatialRelationship.Contains, "ST_Contains(ST_GeomFromWKB(@p0, 4326), \"geom\")")]
    [InlineData(SpatialRelationship.Disjoint, "ST_Disjoint(\"geom\", ST_GeomFromWKB(@p0, 4326))")]
    public void BuildSelectQuery_SpatialRelationships_EmitNativeFunctions(SpatialRelationship relationship, string expected)
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01], relationship, srid: 4326)
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains(expected, result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_CrossSridFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create([0x01], SpatialRelationship.Intersects, srid: 3857)
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Contains("Cross-SRID", ex.Message, StringComparison.Ordinal);
        Assert.Contains("4326", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_NearestNeighborFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateKnnFilter([0x01], count: 5, srid: 4326)
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Contains("nearest-neighbor", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSelectQuery_DistanceFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([0x01], distance: 100, srid: 4326)
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Contains("distance", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSelectQuery_TemporalFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime
            }
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Contains("Temporal filters", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_OutputSrid_ThrowsNotSupported()
    {
        var query = new FeatureQuery { OutputSrid = 3857 };

        var ex = Assert.Throws<NotSupportedException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Contains("Output SRID", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithOrderBy_QuotesFields()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause("name", ascending: true))
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);

        Assert.Contains("ORDER BY \"name\" ASC", result.Sql, StringComparison.Ordinal);
    }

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

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, [fieldName]);

        Assert.Contains($"ORDER BY \"{fieldName}\" ASC", result.Sql, StringComparison.Ordinal);
    }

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
            RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
    }

    [Fact]
    public void BuildCountQuery_GeneratesCountStar()
    {
        var result = RedshiftFeatureQueryBuilder.BuildCountQuery(Mapping(), new FeatureQuery());

        Assert.Contains("SELECT COUNT(*) FROM \"honua\".\"parcels\" WHERE 1=1", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildObjectIdsQuery_SelectsPrimaryKeyOnly()
    {
        var result = RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(Mapping(), new FeatureQuery());

        Assert.Contains("SELECT \"id\" AS \"__objectid\" FROM \"honua\".\"parcels\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_AsBinary", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExtentQuery_GeometryLayer_UsesBoundingBoxAccessors()
    {
        var result = RedshiftFeatureQueryBuilder.BuildExtentQuery(Mapping(), new FeatureQuery());

        Assert.Contains("MIN(ST_XMin(\"geom\"))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MIN(ST_YMin(\"geom\"))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_XMax(\"geom\"))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_YMax(\"geom\"))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("\"geom\" IS NOT NULL", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExtentQuery_GeographyLayer_CastsToGeometry()
    {
        var result = RedshiftFeatureQueryBuilder.BuildExtentQuery(
            Mapping(geometryType: RedshiftGeometryColumnType.Geography), new FeatureQuery());

        Assert.Contains("ST_XMin(ST_GeomFromWKB(ST_AsBinary(\"geom\"), 4326))", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExtentQuery_NoGeometryColumn_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => RedshiftFeatureQueryBuilder.BuildExtentQuery(Mapping(geometryColumn: null), new FeatureQuery()));
        Assert.Contains("no geometry column", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSelectQuery_NullMapping_Throws()
    {
        Assert.Throws<ArgumentNullException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(null!, new FeatureQuery(), _attributes));
    }

    [Fact]
    public void BuildSelectQuery_InvalidWhereSyntax_ThrowsArgumentException()
    {
        var query = new FeatureQuery { Where = "totally invalid (((" };

        Assert.Throws<ArgumentException>(
            () => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
    }

    [Theory]
    [InlineData(StatisticType.Count, "COUNT")]
    [InlineData(StatisticType.Sum, "SUM")]
    [InlineData(StatisticType.Min, "MIN")]
    [InlineData(StatisticType.Max, "MAX")]
    [InlineData(StatisticType.Avg, "AVG")]
    [InlineData(StatisticType.Stddev, "STDDEV_SAMP")]
    [InlineData(StatisticType.Var, "VAR_SAMP")]
    public void BuildStatistics_EachStatisticType_QuotesFieldAndAlias(StatisticType statisticType, string sqlFunction)
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = statisticType,
                OnStatisticField = "area",
                OutStatisticFieldName = "area_stat"
            })
        };

        var result = RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query);

        var expectedExpr = statisticType == StatisticType.Avg
            ? "AVG(CAST(\"area\" AS DOUBLE PRECISION)) AS \"area_stat\""
            : $"{sqlFunction}(\"area\") AS \"area_stat\"";
        Assert.Contains(expectedExpr, result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM \"honua\".\"parcels\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("WHERE 1=1", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("GROUP BY", result.Sql, StringComparison.Ordinal);
        Assert.Empty(result.WhereParameters);
    }

    [Fact]
    public void BuildStatistics_WithGroupBy_ProjectsAndGroupsQuotedColumns()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "area",
                OutStatisticFieldName = "area_sum"
            }),
            GroupByFields = ImmutableArray.Create("type", "name")
        };

        var result = RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query);

        Assert.Contains("SELECT \"type\", \"name\", SUM(\"area\") AS \"area_sum\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("GROUP BY \"type\", \"name\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_WhereObjectIdsAndSpatialFilter_MatchCountEnvelope()
    {
        var geometry = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            Where = "type = 'commercial'",
            ObjectIds = ImmutableArray.Create(7L),
            SpatialFilter = SpatialFilter.Create(geometry, SpatialRelationship.Intersects, 4326),
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "n"
            })
        };
        var mapping = Mapping();

        var statistics = RedshiftFeatureQueryBuilder.BuildStatistics(mapping, query);
        var count = RedshiftFeatureQueryBuilder.BuildCountQuery(mapping, query);

        Assert.Equal(FilterTail(count.Sql), FilterTail(statistics.Sql));
        Assert.Equal(count.WhereParameters.ToArray(), statistics.WhereParameters.ToArray());
        Assert.Contains("COUNT(\"id\") AS \"n\"", statistics.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_UnsupportedStatisticType_ThrowsClearError()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = (StatisticType)42,
                OnStatisticField = "area",
                OutStatisticFieldName = "area_stat"
            })
        };

        var ex = Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query));

        Assert.Contains("not supported", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Redshift", ex.Message, StringComparison.Ordinal);
        Assert.Contains("42", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_UnsafeFieldName_Throws()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "area;drop",
                OutStatisticFieldName = "area_sum"
            })
        };

        Assert.Throws<ArgumentException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query));
    }

    [Fact]
    public void BuildStatistics_TemporalFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime
            },
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "n"
            })
        };

        var ex = Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query));
        Assert.Contains("Temporal filters", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_HavingOrderByLimitAndOffset_BoundTheAggregateResult()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "area",
                OutStatisticFieldName = "area_sum"
            }),
            GroupByFields = ImmutableArray.Create("type"),
            Having = ImmutableArray.Create(new HavingCondition
            {
                StatisticType = StatisticType.Sum,
                OnStatisticField = "area",
                Operator = HavingComparisonOperator.GreaterThan,
                Value = 2600
            }),
            OrderBy = ImmutableArray.Create(new OrderByClause("AREA_SUM", ascending: false), new OrderByClause("type", ascending: true)),
            Limit = 2,
            Offset = 1
        };

        var result = RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query);

        var havingAt = result.Sql.IndexOf("HAVING SUM(\"area\") > @p0", StringComparison.Ordinal);
        var orderAt = result.Sql.IndexOf("ORDER BY \"area_sum\" DESC, \"type\" ASC", StringComparison.Ordinal);
        var limitAt = result.Sql.IndexOf("LIMIT @p1", StringComparison.Ordinal);
        var offsetAt = result.Sql.IndexOf("OFFSET @p2", StringComparison.Ordinal);
        Assert.True(havingAt > 0 && orderAt > havingAt && limitAt > orderAt && offsetAt > limitAt, result.Sql);
        Assert.Equal(new object[] { 2600d, 2, 1 }, result.WhereParameters.ToArray());
    }

    [Fact]
    public void BuildStatistics_OffsetWithoutOrderBy_DoesNotOrderByThePrimaryKey()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "n"
            }),
            Offset = 4
        };

        var result = RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query);

        Assert.Contains("ORDER BY \"n\" OFFSET @p0", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY \"id\"", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object[] { 4 }, result.WhereParameters.ToArray());
    }

    [Fact]
    public void BuildStatistics_UnknownOrderByField_Throws()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "id",
                OutStatisticFieldName = "n"
            }),
            OrderBy = ImmutableArray.Create(new OrderByClause("area;drop"))
        };

        var ex = Assert.Throws<ArgumentException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query));
        Assert.Contains("order-by", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildQueries_EnforcedSqlFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            EnforcedSqlFilter = new Honua.Core.Queries.Filters.SqlFragment("tenant_id = @p0", [42])
        };

        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildCountQuery(Mapping(), query, _attributes));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(Mapping(), query, _attributes));
        Assert.Throws<NotSupportedException>(() => RedshiftFeatureQueryBuilder.BuildExtentQuery(Mapping(), query, _attributes));
    }

    [Fact]
    public void BuildSelectQuery_GeographySpatialFilterWithEwkb_CastsColumnToGeometryAndStripsSrid()
    {
        // Little-endian EWKB POINT with SRID flag (0x20000001) and embedded SRID 4326.
        byte[] ewkbPoint =
        [
            0x01,
            0x01, 0x00, 0x00, 0x20,
            0xE6, 0x10, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        ];
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(ewkbPoint, SpatialRelationship.Intersects, srid: 4326)
        };

        var result = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(geometryType: RedshiftGeometryColumnType.Geography), query, _attributes);

        Assert.Contains("ST_Intersects(ST_GeomFromWKB(ST_AsBinary(\"geom\"), 4326), ST_GeomFromWKB(@p0, 4326))", result.Sql, StringComparison.Ordinal);
        var boundWkb = Assert.IsType<byte[]>(Assert.Single(result.WhereParameters));
        Assert.Equal(21, boundWkb.Length);
        Assert.Equal(0x00, boundWkb[4]);
    }

    [Fact]
    public void BuildQueries_UndeclaredFieldReference_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(), new FeatureQuery { Where = "secret_col = 'x'" }, _attributes));
        Assert.Throws<ArgumentException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(), new FeatureQuery { OrderBy = [OrderByClause.Asc("secret_col")] }, _attributes));
        Assert.Throws<ArgumentException>(() => RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(),
            new FeatureQuery
            {
                TextSearch = new FeatureTextSearch(["secret_col"], [new FeatureSearchTerm[] { new("a", false) }])
            },
            _attributes));
        Assert.Throws<ArgumentException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(
            Mapping(),
            new FeatureQuery
            {
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "secret_col", OutStatisticFieldName = "s" }]
            },
            _attributes));
        Assert.Throws<ArgumentException>(() => RedshiftFeatureQueryBuilder.BuildStatistics(
            Mapping(),
            new FeatureQuery
            {
                OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "id", OutStatisticFieldName = "n" }],
                GroupByFields = ["secret_col"]
            },
            _attributes));
    }

    [UnitTest]
    public void BuildStatistics_OrderByGroupByFieldWithDifferentCasing_QuotesCanonicalDeclaredColumnName()
    {
        string[] declared = ["Region", "Area"];
        var query = new FeatureQuery
        {
            GroupByFields = ["region"],
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "area", OutStatisticFieldName = "total_area" }],
            OrderBy = [OrderByClause.Desc("REGION")]
        };

        var result = RedshiftFeatureQueryBuilder.BuildStatistics(Mapping(), query, declared);

        Assert.Contains("GROUP BY \"Region\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"Region\" DESC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY \"region\"", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY \"REGION\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_PagedWithCallerOrderBy_AppendsPrimaryKeyTieBreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("type")),
            Limit = 100,
            Offset = 100
        };

        var select = RedshiftFeatureQueryBuilder.BuildSelectQuery(Mapping(), query, _attributes);
        var objectIds = RedshiftFeatureQueryBuilder.BuildObjectIdsQuery(Mapping(), query, _attributes);

        Assert.Contains("ORDER BY \"type\" ASC, \"id\" ASC LIMIT @p0 OFFSET @p1", select.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"type\" ASC, \"id\" ASC LIMIT @p0 OFFSET @p1", objectIds.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_UnpagedOrPrimaryKeyOrdered_OmitsExtraTieBreaker()
    {
        var unpaged = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(),
            new FeatureQuery { OrderBy = ImmutableArray.Create(OrderByClause.Asc("type")) },
            _attributes);
        var keyOrdered = RedshiftFeatureQueryBuilder.BuildSelectQuery(
            Mapping(),
            new FeatureQuery { OrderBy = ImmutableArray.Create(OrderByClause.Desc("ID")), Limit = 10 },
            _attributes);

        Assert.EndsWith("ORDER BY \"type\" ASC", unpaged.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"id\" DESC LIMIT @p0", keyOrdered.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\" DESC, \"id\" ASC", keyOrdered.Sql, StringComparison.Ordinal);
    }

    private static string FilterTail(string sql)
    {
        const string marker = "WHERE 1=1";
        var index = sql.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, sql);
        return sql[index..];
    }
}
