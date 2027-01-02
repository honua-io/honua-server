// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.Infrastructure;

namespace Honua.Db.DuckDB.Tests;

public class DuckDBFeatureQueryBuilderTests
{
    private readonly DuckDBFeatureQueryBuilder _builder;
    private const int TestLayerId = 0;

    public DuckDBFeatureQueryBuilderTests()
    {
        var mapping = new DuckDBLayerMapping
        {
            LayerId = TestLayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name", "area", "type"]
        };

        var registry = new DuckDBLayerRegistry([mapping]);
        _builder = new DuckDBFeatureQueryBuilder(registry);
    }

    [Fact]
    public void TextSearch_ExecutedPredicate_PreservesLiteralBooleanAndNullSemantics()
    {
        using var connection = new global::DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        var search = new FeatureTextSearch(["name", "type"],
            [new FeatureSearchTerm[] { new("harbor%_", false), new("closed", true) },
             new FeatureSearchTerm[] { new("o'reilly", false) }]);
        var predicate = FeatureTextSearchSql.Build(search, field => "\"" + field + "\"", text =>
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p" + command.Parameters.Count;
            parameter.Value = text;
            command.Parameters.Add(parameter);
            return "$" + parameter.ParameterName;
        }, (column, value) => $"STRPOS({column}, {value})");
        command.CommandText = """
            SELECT id FROM (VALUES
              (1, 'HARBOR%_front', NULL),
              (2, 'harborXYfront', NULL),
              (3, 'Harbor%_front', 'closed'),
              (4, NULL, 'O''Reilly'),
              (5, NULL, NULL)) AS rows(id, name, type)
            WHERE
            """ + predicate + " ORDER BY id";

        using var reader = command.ExecuteReader();
        var ids = new List<int>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt32(0));
        }
        Assert.Equal([1, 4], ids);
    }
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
        var result = _builder.BuildSelectQuery(TestLayerId, query);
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
        var result = _builder.BuildSelectQuery(TestLayerId, new FeatureQuery { AfterFeatureId = 41, Limit = 10 });

        Assert.Matches(@"WHERE .* > .* ORDER BY ", result.Sql.ReplaceLineEndings(" "));
        Assert.Contains(41L, result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_DefaultQuery_GeneratesCorrectSql()
    {
        var query = new FeatureQuery();

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("SELECT \"id\", ST_AsWKB(\"geom\")", result.Sql);
        Assert.Contains("\"name\", \"area\", \"type\"", result.Sql);
        Assert.Contains("FROM \"parcels\"", result.Sql);
        Assert.Contains("WHERE 1=1", result.Sql);
        Assert.Empty(result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_WithOutFields_ProjectsOnlyRequestedColumns()
    {
        var query = new FeatureQuery
        {
            OutFields = ImmutableArray.Create("name", "area")
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("\"name\", \"area\"", result.Sql);
        Assert.DoesNotContain("\"type\"", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_ExcludeAttributes_NoAttributeColumns()
    {
        var query = new FeatureQuery { ExcludeAttributes = true };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.DoesNotContain("\"name\"", result.Sql);
        Assert.DoesNotContain("\"area\"", result.Sql);
        Assert.DoesNotContain("\"type\"", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_EmptyOutFields_OmitsAttributeColumns()
    {
        var defaults = _builder.BuildSelectQuery(TestLayerId, new FeatureQuery());
        Assert.Contains("\"name\"", defaults.Sql);
        Assert.Contains("\"area\"", defaults.Sql);
        Assert.Contains("\"type\"", defaults.Sql);

        var unset = _builder.BuildSelectQuery(TestLayerId, new FeatureQuery { OutFields = default(ImmutableArray<string>) });
        Assert.Contains("\"name\"", unset.Sql);
        Assert.Contains("\"area\"", unset.Sql);
        Assert.Contains("\"type\"", unset.Sql);

        var result = _builder.BuildSelectQuery(TestLayerId, new FeatureQuery { OutFields = ImmutableArray<string>.Empty });

        Assert.DoesNotContain("\"name\"", result.Sql);
        Assert.DoesNotContain("\"area\"", result.Sql);
        Assert.DoesNotContain("\"type\"", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_WithPagination_GeneratesLimitOffset()
    {
        var query = new FeatureQuery { Limit = 10, Offset = 20 };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("LIMIT $1", result.Sql);
        Assert.Contains("OFFSET $2", result.Sql);
        Assert.Equal(10, result.WhereParameters[0]);
        Assert.Equal(20, result.WhereParameters[1]);
    }

    [Fact]
    public void BuildSelectQuery_WithObjectIds_GeneratesInClause()
    {
        var query = new FeatureQuery
        {
            ObjectIds = ImmutableArray.Create(1L, 2L, 3L)
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("\"id\" IN ($1, $2, $3)", result.Sql);
        Assert.Equal(3, result.WhereParameters.Count);
    }

    [Fact]
    public void BuildCountQuery_GeneratesCorrectSql()
    {
        var query = new FeatureQuery();

        var result = _builder.BuildCountQuery(TestLayerId, query);

        Assert.Contains("SELECT COUNT(*) FROM \"parcels\" WHERE 1=1", result.Sql);
    }

    [Fact]
    public void BuildObjectIdsQuery_GeneratesCorrectSql()
    {
        var query = new FeatureQuery();

        var result = _builder.BuildObjectIdsQuery(TestLayerId, query);

        Assert.Contains("SELECT \"id\" FROM \"parcels\" WHERE 1=1", result.Sql);
    }

    [Fact]
    public void BuildExtentQuery_GeneratesStExtent()
    {
        var result = _builder.BuildExtentQuery(TestLayerId, null);

        Assert.Contains("MIN(ST_XMin(\"geom\"))", result.Sql);
        Assert.Contains("MIN(ST_YMin(\"geom\"))", result.Sql);
        Assert.Contains("MAX(ST_XMax(\"geom\"))", result.Sql);
        Assert.Contains("MAX(ST_YMax(\"geom\"))", result.Sql);
    }

    [Fact]
    public void BuildSelectGeoJsonQuery_UsesST_AsGeoJSON()
    {
        var query = new FeatureQuery();

        var result = _builder.BuildSelectGeoJsonQuery(TestLayerId, query);

        Assert.Contains("ST_AsGeoJSON(\"geom\")", result.Sql);
    }

    [Fact]
    public void BuildStatisticsQuery_GeneratesAggregates()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Sum,
                    OnStatisticField = "area",
                    OutStatisticFieldName = "total_area"
                },
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "count_name"
                }),
            GroupByFields = ImmutableArray.Create("type")
        };

        var result = _builder.BuildStatisticsQuery(TestLayerId, query);

        Assert.Contains("SUM(\"area\") AS \"total_area\"", result.Sql);
        Assert.Contains("COUNT(\"name\") AS \"count_name\"", result.Sql);
        Assert.Contains("GROUP BY \"type\"", result.Sql);
        Assert.DoesNotContain("ORDER BY", result.Sql);
    }

    [Fact]
    public void BuildStatisticsQuery_WithGroupsAndLimitWithoutOrderBy_OrdersByGroupFields()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "count_name"
                }),
            GroupByFields = ImmutableArray.Create("type", "name"),
            Limit = 50,
            Offset = 10
        };

        var result = _builder.BuildStatisticsQuery(TestLayerId, query);

        Assert.Contains("ORDER BY \"type\" ASC, \"name\" ASC LIMIT $1 OFFSET $2", result.Sql);
        Assert.Equal(new object[] { 50, 10 }, result.WhereParameters);
    }

    // An aggregate result set's columns are the declared statistic aliases plus the
    // group-by fields, so ORDER BY must be able to name them. Each clause is re-resolved
    // against those declarations, so only a declared name can reach the SQL.
    [Fact]
    public void BuildStatisticsQuery_WithOrderByStatisticAliasAndGroupByField_EmitsOrderBy()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "count_name"
                }),
            GroupByFields = ImmutableArray.Create("type"),
            OrderBy = ImmutableArray.Create(
                new OrderByClause("count_name", ascending: false),
                new OrderByClause("type"))
        };

        var result = _builder.BuildStatisticsQuery(TestLayerId, query);

        Assert.Contains("ORDER BY \"count_name\" DESC, \"type\" ASC", result.Sql);
    }

    [Fact]
    public void BuildStatisticsQuery_PagedWithOrderByStatisticAlias_BreaksTiesByGroupByField()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "count_name"
                }),
            GroupByFields = ImmutableArray.Create("type"),
            OrderBy = ImmutableArray.Create(new OrderByClause("count_name", ascending: false)),
            Limit = 2,
            Offset = 2
        };

        var result = _builder.BuildStatisticsQuery(TestLayerId, query);

        Assert.Contains("ORDER BY \"count_name\" DESC, \"type\" ASC LIMIT", result.Sql);
    }

    [Fact]
    public void BuildStatisticsQuery_WithNonAsciiAlias_QuotesAliasInOrderBy()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "件数"
                }),
            GroupByFields = ImmutableArray.Create("type"),
            OrderBy = ImmutableArray.Create(new OrderByClause("件数", ascending: false))
        };

        var result = _builder.BuildStatisticsQuery(TestLayerId, query);

        Assert.Contains("COUNT(\"name\") AS \"件数\"", result.Sql);
        Assert.Contains("ORDER BY \"件数\" DESC", result.Sql);
    }

    [Theory]
    [InlineData("bad\"alias")]
    [InlineData("count name")]
    [InlineData("alias\n")]
    public void BuildStatisticsQuery_WithInvalidAlias_Throws(string alias)
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = alias
                })
        };

        Assert.Throws<ArgumentException>(() => _builder.BuildStatisticsQuery(TestLayerId, query));
    }

    [Fact]
    public void BuildStatisticsQuery_WithOrderByUndeclaredField_Throws()
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "name",
                    OutStatisticFieldName = "count_name"
                }),
            GroupByFields = ImmutableArray.Create("type"),
            OrderBy = ImmutableArray.Create(new OrderByClause("area"))
        };

        Assert.Throws<ArgumentException>(() => _builder.BuildStatisticsQuery(TestLayerId, query));
    }

    [Fact]
    public void BuildOptimizedSelectQuery_IncludesWindowCount()
    {
        var query = new FeatureQuery { Limit = 10, Offset = 0 };

        var result = _builder.BuildOptimizedSelectQuery(TestLayerId, query);

        Assert.Contains("COUNT(*) OVER() AS __honua_total_count", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_WithSpatialFilter_GeneratesStIntersects()
    {
        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(wkb, SpatialRelationship.Intersects, 4326)
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        // Filter SRID matches layer SRID (4326) — no transform required.
        Assert.Contains("ST_Intersects(\"geom\", ST_GeomFromWKB($", result.Sql);
        Assert.DoesNotContain("ST_Transform(", result.Sql);
        Assert.Contains(wkb, result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_WithinFilter_LeadsWithFilterGeometry()
    {
        // GSR esriSpatialRelWithin = filter geometry is within feature geometry, so the filter
        // geometry must be the FIRST operand: ST_Within(filter, feature). Leading with the
        // feature column inverts the relationship and returns the wrong (empty) set.
        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(wkb, SpatialRelationship.Within, 4326)
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ST_Within(ST_GeomFromWKB($", result.Sql);
        Assert.DoesNotContain("ST_Within(\"geom\"", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_ContainsFilter_LeadsWithFilterGeometry()
    {
        // GSR esriSpatialRelContains = filter geometry contains feature geometry: the filter
        // geometry must be the FIRST operand, ST_Contains(filter, feature).
        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(wkb, SpatialRelationship.Contains, 4326)
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ST_Contains(ST_GeomFromWKB($", result.Sql);
        Assert.DoesNotContain("ST_Contains(\"geom\"", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_SpatialFilter_DifferentSrid_TransformsToLayerSrid()
    {
        // Layer is 4326; client supplies a Web Mercator (3857) filter geometry.
        // The SQL must transform the filter into the layer SRID before predicates run.
        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(wkb, SpatialRelationship.Intersects, 3857)
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ST_Transform(ST_GeomFromWKB($", result.Sql);
        Assert.Contains("'EPSG:3857', 'EPSG:4326', always_xy := true", result.Sql);
        Assert.Contains("ST_Intersects(\"geom\", ST_Transform(ST_GeomFromWKB($", result.Sql);
        Assert.Contains(wkb, result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_OutputSrid_ReprojectsWithAlwaysXy()
    {
        // Layer is 4326; client requests Web Mercator (3857) output. The output geometry
        // expression must reproject with always_xy := true so DuckDB keeps X=lon/Y=lat order
        // and does not transpose axes for the geographic source CRS.
        var query = new FeatureQuery
        {
            OutputSrid = 3857
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ST_Transform(\"geom\", 'EPSG:4326', 'EPSG:3857', always_xy := true)", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_SpatialFilter_NoSrid_DoesNotTransform()
    {
        // When the filter SRID is unspecified the builder should not invent a transform;
        // the geometry is assumed to already be in the layer's CRS.
        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(wkb, SpatialRelationship.Intersects)
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ST_Intersects(\"geom\", ST_GeomFromWKB($", result.Sql);
        Assert.DoesNotContain("ST_Transform(", result.Sql);
    }

    [Fact]
    public void BuildMvtTileQuery_ThrowsNotSupported()
    {
        Assert.Throws<NotSupportedException>(() =>
            _builder.BuildMvtTileQuery(TestLayerId, 0, 0, 0, null,
                new Core.Features.Tiles.TileOptions(),
                new Core.Configuration.TileLimits()));
    }

    [Fact]
    public void BuildH3AggregationQuery_BasicResolution_EmitsDuckDbH3PushdownSql()
    {
        var result = _builder.BuildH3AggregationQuery(
            TestLayerId,
            new FeatureQuery(),
            new H3AggregationQuery
            {
                Resolution = 7,
                MaxCells = 500,
            });

        Assert.Contains("h3_latlng_to_cell(ST_Y(ST_Centroid(\"geom\")), ST_X(ST_Centroid(\"geom\")), $1)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("h3_h3_to_string(_h3cell) AS \"cellIndex\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_AsGeoJSON(ST_GeomFromText(h3_cell_to_boundary_wkt(_h3cell))) AS \"cellGeometry\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("COUNT(\"id\") AS \"count\"", result.Sql, StringComparison.Ordinal);
        Assert.Contains("GROUP BY _h3cell ORDER BY COUNT(*) DESC LIMIT $2", result.Sql, StringComparison.Ordinal);
        Assert.Equal(7, result.WhereParameters[0]);
        Assert.Equal(500, result.WhereParameters[1]);
    }

    [Fact]
    public void BuildH3AggregationQuery_WithSummaryDefinitions_RejectsUnsupportedSummary()
    {
        var query = new H3AggregationQuery
        {
            Resolution = 7,
            SummaryDefinitions = [new() { Id = "total_area", Kind = SpatialAggregationSummaryKind.Sum, Field = "area" }]
        };

        Assert.Throws<NotSupportedException>(() => _builder.BuildH3AggregationQuery(TestLayerId, new FeatureQuery(), query));
    }

    [Fact]
    public void BuildH3AggregationQuery_WithPolyfillKRingAndNon4326Layer_TransformsTo4326AndExpandsDisk()
    {
        var projectedMapping = new DuckDBLayerMapping
        {
            LayerId = 99,
            TableName = "parcels_3857",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 3857,
            AttributeColumns = ["area"],
            BboxColumn = "bbox",
        };
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([projectedMapping]));
        var result = builder.BuildH3AggregationQuery(
            99,
            new FeatureQuery(),
            new H3AggregationQuery
            {
                Resolution = 6,
                PolyfillGeometry = [0x01, 0x03, 0x00, 0x00, 0x00],
                PolyfillSrid = 4326,
                KRingDistance = 1,
                OutStatistics = ImmutableArray.Create(new StatisticDefinition
                {
                    StatisticType = StatisticType.Sum,
                    OnStatisticField = "area",
                    OutStatisticFieldName = "total_area",
                }),
                MaxCells = 100,
            });

        Assert.Contains("WITH polyfill_cells AS (SELECT UNNEST(h3_polygon_wkt_to_cells(", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_Transform(\"geom\", 'EPSG:3857', 'EPSG:4326', always_xy := true)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("UNNEST(h3_grid_disk(a._h3cell,", result.Sql, StringComparison.Ordinal);
        Assert.Contains("SUM(a.\"total_area\") AS \"total_area\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithGeoParquetBboxColumn_PushesDownRowGroupBboxPredicates()
    {
        var mapping = new DuckDBLayerMapping
        {
            LayerId = 12,
            TableName = "s3_parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            BboxColumn = "bbox",
        };
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([mapping]));
        var filter = SpatialFilter.Create(
            geometry: [0x01, 0x03, 0x00, 0x00, 0x00],
            spatialRelationship: SpatialRelationship.Intersects,
            srid: 4326,
            isSimpleEnvelope: true,
            envelopeMinX: -122.5,
            envelopeMinY: 37.7,
            envelopeMaxX: -122.3,
            envelopeMaxY: 37.8);

        var result = builder.BuildSelectQuery(12, new FeatureQuery { SpatialFilter = filter });

        Assert.Contains("\"bbox\".xmax >= $1 AND \"bbox\".xmin <= $2 AND \"bbox\".ymax >= $3 AND \"bbox\".ymin <= $4", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_Intersects(\"geom\", ST_GeomFromWKB($5))", result.Sql, StringComparison.Ordinal);
        Assert.Equal(-122.5, result.WhereParameters[0]);
        Assert.Equal(-122.3, result.WhereParameters[1]);
        Assert.Equal(37.7, result.WhereParameters[2]);
        Assert.Equal(37.8, result.WhereParameters[3]);
    }

    [Fact]
    public void BuildSelectQuery_WithProjectedEnvelope_SkipsSourceBboxCovering()
    {
        var mapping = new DuckDBLayerMapping
        {
            LayerId = TestLayerId,
            TableName = "s3_parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4326,
            BboxColumn = "bbox",
            AttributeColumns = [],
        };
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([mapping]));
        var filter = SpatialFilter.Create(
            geometry: [0x01, 0x03, 0x00, 0x00, 0x00],
            spatialRelationship: SpatialRelationship.Intersects,
            srid: 3857,
            isSimpleEnvelope: true,
            envelopeMinX: -13636638,
            envelopeMinY: 4531198,
            envelopeMaxX: -13614374,
            envelopeMaxY: 4545279);

        var result = builder.BuildSelectQuery(TestLayerId, new FeatureQuery { SpatialFilter = filter });

        Assert.DoesNotContain(".xmax", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_Intersects(", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_Transform(", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectFlatGeobufQuery_ThrowsNotSupported()
    {
        Assert.Throws<NotSupportedException>(() =>
            _builder.BuildSelectFlatGeobufQuery(null!, TestLayerId, new FeatureQuery()));
    }

    [Theory]
    [InlineData("valid_field", "Robert'; DROP TABLE--")]
    [InlineData("Robert'; DROP TABLE--", "valid_alias")]
    [InlineData("valid_field", "has space")]
    [InlineData("valid_field", "has.dot")]
    public void BuildStatisticsQuery_InvalidFieldNames_Throws(string onField, string outField)
    {
        var query = new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = onField,
                    OutStatisticFieldName = outField
                })
        };

        Assert.Throws<ArgumentException>(() =>
            _builder.BuildStatisticsQuery(TestLayerId, query));
    }

    [Theory]
    [InlineData("'; DROP TABLE parcels--")]
    [InlineData("month'; DROP TABLE")]
    [InlineData("INVALID")]
    public void BuildDateBinsQuery_InvalidCalendarUnit_Throws(string calendarUnit)
    {
        var dateBin = new DateBinDefinition
        {
            BinField = "created_date",
            CalendarUnit = calendarUnit
        };

        Assert.Throws<ArgumentException>(() =>
            _builder.BuildDateBinsQuery(TestLayerId, new FeatureQuery(), dateBin));
    }

    [Theory]
    [InlineData("year")]
    [InlineData("Month")]
    [InlineData("DAY")]
    public void BuildDateBinsQuery_ValidCalendarUnit_Succeeds(string calendarUnit)
    {
        var dateBin = new DateBinDefinition
        {
            BinField = "name",
            CalendarUnit = calendarUnit
        };

        var result = _builder.BuildDateBinsQuery(TestLayerId, new FeatureQuery(), dateBin);

        Assert.Contains("date_trunc('" + calendarUnit.ToLowerInvariant() + "'", result.Sql);
    }

    [Fact]
    public void BuildBinsQuery_DateBinWithStatistics_ComputesTheStatistics()
    {
        var bin = new BinDefinition
        {
            Type = BinType.Date,
            Field = "name",
            DateBin = new DateBinDefinition { BinField = "name", CalendarUnit = "year" },
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Max,
                    OnStatisticField = "area",
                    OutStatisticFieldName = "max_area"
                }
            ]
        };

        var result = _builder.BuildBinsQuery(TestLayerId, new FeatureQuery(), bin);

        Assert.Contains("max_area", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_UnknownLayerId_Throws()
    {
        Assert.Throws<KeyNotFoundException>(() =>
            _builder.BuildSelectQuery(999, new FeatureQuery()));
    }

    [Theory]
    [InlineData("populaton > 1000")]          // misspelled — not in mapping
    [InlineData("nonexistent = 'foo'")]        // entirely unknown field
    [InlineData("nonexistent IS NULL")]        // null-check form
    [InlineData("nonexistent IS NOT NULL")]    // null-check with NOT
    public void BuildSelectQuery_WhereReferencesUnknownField_ThrowsArgumentException(string where)
    {
        var query = new FeatureQuery { Where = where };

        var ex = Assert.Throws<ArgumentException>(() =>
            _builder.BuildSelectQuery(TestLayerId, query));

        Assert.Contains("not declared on layer", ex.Message);
    }

    [Theory]
    [InlineData("name = 'foo'")]       // name is in mapping
    [InlineData("area > 100")]         // area is in mapping
    [InlineData("type IS NULL")]       // type is in mapping
    [InlineData("NAME = 'foo'")]       // case-insensitive match
    public void BuildSelectQuery_WhereReferencesKnownField_Succeeds(string where)
    {
        var query = new FeatureQuery { Where = where };

        // Should not throw — known fields must pass the layer-membership check.
        var result = _builder.BuildSelectQuery(TestLayerId, query);
        Assert.NotEmpty(result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_WithOrderBy_GeneratesOrderClause()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(
                OrderByClause.Asc("name"),
                OrderByClause.Desc("area"))
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ORDER BY \"name\" ASC, \"area\" DESC", result.Sql);
    }

    [Theory]
    [InlineData("eo:cloud_cover")]
    [InlineData("owner.name")]
    [InlineData("cloud-cover")]
    public void BuildSelectQuery_WithExtendedOrderByField_QuotesSingleIdentifier(string field)
    {
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([
            new DuckDBLayerMapping
            {
                LayerId = TestLayerId,
                TableName = "parcels",
                GeometryColumn = "geom",
                ObjectIdColumn = "id",
                Srid = 4326,
                AttributeColumns = [field]
            }
        ]));
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc(field))
        };

        var result = builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains($"ORDER BY \"{field}\" ASC", result.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("name;DROP")]
    [InlineData("owner name")]
    [InlineData("name/name")]
    public void BuildSelectQuery_WithUnsafeOrderByField_Throws(string field)
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc(field))
        };

        Assert.Throws<ArgumentException>(() => _builder.BuildSelectQuery(TestLayerId, query));
    }

    [Fact]
    public void BuildTemporalExtentQuery_GeneratesMinMax()
    {
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([
            new DuckDBLayerMapping
            {
                LayerId = TestLayerId,
                TableName = "parcels",
                GeometryColumn = "geom",
                ObjectIdColumn = "id",
                Srid = 4326,
                AttributeColumns = ["created_date"]
            }
        ]));

        var result = builder.BuildTemporalExtentQuery(TestLayerId, "created_date", TemporalPropertyType.DateTime);

        Assert.Contains("MIN(\"created_date\") AS min_value", result.Sql);
        Assert.Contains("MAX(\"created_date\") AS max_value", result.Sql);
    }

    [Fact]
    public void BuildSelectQuery_WithinDistance_GeographicSrid_UsesSpheroidDistance()
    {
        // Default fixture SRID is 4326 (geographic) — must use ST_Distance_Spheroid
        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter(wkb, 1000.0, DistanceUnit.Meters)
        };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("ST_Distance_Spheroid(", result.Sql);
        // DuckDB spheroid functions expect lat/lon axis order; the stored WKB is lon/lat, so both
        // operands are flipped before the geodesic distance is computed.
        Assert.Contains("ST_Distance_Spheroid(ST_FlipCoordinates(\"geom\"), ST_FlipCoordinates(", result.Sql);
        Assert.DoesNotContain("ST_DWithin(", result.Sql);
        Assert.Contains(1000.0, result.WhereParameters.OfType<double>());
    }

    [Fact]
    public void BuildSelectQuery_WithinDistance_UnlistedGeographicSrid_Throws()
    {
        // EPSG:4674 (SIRGAS 2000) is a geographic degree CRS but is not in the geodesic allowlist.
        // Running planar ST_DWithin(metres) against degrees would match the whole planet, so the
        // builder must reject the distance filter rather than emit silently-wrong SQL.
        var geographicMapping = new DuckDBLayerMapping
        {
            LayerId = 1,
            TableName = "parcels_sirgas",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4674,
            AttributeColumns = ["name"]
        };
        var registry = new DuckDBLayerRegistry([geographicMapping]);
        var builder = new DuckDBFeatureQueryBuilder(registry);

        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter(wkb, 1000.0, DistanceUnit.Meters)
        };

        Assert.Throws<NotSupportedException>(() => builder.BuildSelectQuery(1, query));
    }

    [Fact]
    public void BuildSelectQuery_WithinDistance_Nad27_TransformsToWgs84BeforeSpheroid()
    {
        // NAD27 degrees are not WGS 84. The spatial extension shifts them to EPSG:4326
        // before ST_Distance_Spheroid; measuring the stored degrees would skip that shift.
        var geographicMapping = new DuckDBLayerMapping
        {
            LayerId = 1,
            TableName = "parcels_nad27",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 4267,
            AttributeColumns = ["name"]
        };
        var registry = new DuckDBLayerRegistry([geographicMapping]);
        var builder = new DuckDBFeatureQueryBuilder(registry);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([1, 2, 3, 4], 1000.0, DistanceUnit.Meters)
        };

        var result = builder.BuildSelectQuery(1, query);

        Assert.Contains(
            "ST_Distance_Spheroid(ST_FlipCoordinates(ST_Transform(\"geom\", 'EPSG:4267', 'EPSG:4326', always_xy := true)), ST_FlipCoordinates(ST_Transform(ST_GeomFromWKB($1), 'EPSG:4267', 'EPSG:4326', always_xy := true)))",
            result.Sql,
            StringComparison.Ordinal);
        Assert.DoesNotContain("ST_DWithin(", result.Sql, StringComparison.Ordinal);
        Assert.Contains(1000.0, result.WhereParameters.OfType<double>());
    }

    [Fact]
    public void BuildSelectQuery_WithinDistance_ProjectedSrid_UsesDWithin()
    {
        // UTM zone 10N (SRID 32610) is a projected CRS — meters are CRS units
        var projectedMapping = new DuckDBLayerMapping
        {
            LayerId = 1,
            TableName = "parcels_utm",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = 32610,
            AttributeColumns = ["name"]
        };
        var registry = new DuckDBLayerRegistry([projectedMapping]);
        var projectedBuilder = new DuckDBFeatureQueryBuilder(registry);

        var wkb = new byte[] { 1, 2, 3, 4 };
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter(wkb, 500.0, DistanceUnit.Meters)
        };

        var result = projectedBuilder.BuildSelectQuery(1, query);

        Assert.Contains("ST_DWithin(", result.Sql);
        Assert.DoesNotContain("ST_Distance_Spheroid(", result.Sql);
        Assert.Contains(500.0, result.WhereParameters.OfType<double>());
    }

    [Theory]
    [InlineData(2227, 1200d / 3937d)]
    [InlineData(2229, 1200d / 3937d)]
    [InlineData(2223, 0.3048d)]
    public void BuildSelectQuery_WithinDistance_FootProjectedSrid_ScalesMeterDistanceToNativeUnits(int srid, double metersPerUnit)
    {
        var projectedMapping = new DuckDBLayerMapping
        {
            LayerId = 2,
            TableName = "parcels_state_plane",
            GeometryColumn = "geom",
            ObjectIdColumn = "id",
            Srid = srid,
            AttributeColumns = ["name"]
        };
        var builder = new DuckDBFeatureQueryBuilder(new DuckDBLayerRegistry([projectedMapping]));

        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([1, 2, 3, 4], 100.0, DistanceUnit.Meters)
        };

        var result = builder.BuildSelectQuery(2, query);

        Assert.Contains("ST_DWithin(", result.Sql);
        var boundDistance = Assert.Single(result.WhereParameters.OfType<double>());
        Assert.Equal(100.0 / metersPerUnit, boundDistance, precision: 9);
    }

    [Fact]
    public void BuildSelectQuery_WithEnforcedSqlFilter_IncludesFilterInWhereClause()
    {
        // EnforcedSqlFilter uses @pN notation; DuckDB builder converts to positional $N.
        var fragment = new SqlFragment("\"status\" = @p0", new object?[] { "active" });
        var query = new FeatureQuery { EnforcedSqlFilter = fragment };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        Assert.Contains("AND (\"status\" = $1)", result.Sql);
        Assert.Contains("active", result.WhereParameters);
    }

    [Fact]
    public void BuildSelectQuery_WithEnforcedSqlFilterAndSqlFilter_EnforcedAppearsFirst()
    {
        var enforced = new SqlFragment("\"tenant_id\" = @p0", new object?[] { 42 });
        var caller = new SqlFragment("\"status\" = @p0", new object?[] { "active" });
        var query = new FeatureQuery { EnforcedSqlFilter = enforced, SqlFilter = caller };

        var result = _builder.BuildSelectQuery(TestLayerId, query);

        // Scope the ordering check to the WHERE clause so column names in SELECT don't skew positions.
        var whereStart = result.Sql.IndexOf("WHERE 1=1", StringComparison.Ordinal);
        Assert.True(whereStart >= 0, "SQL must contain WHERE 1=1");
        var whereClause = result.Sql[whereStart..];
        var enforcedPos = whereClause.IndexOf("tenant_id", StringComparison.Ordinal);
        var callerPos = whereClause.IndexOf("status", StringComparison.Ordinal);
        Assert.True(enforcedPos < callerPos, "EnforcedSqlFilter must precede SqlFilter in the generated SQL.");
        // Both parameter values should appear.
        Assert.Contains(42, result.WhereParameters.OfType<int>().Cast<object>());
        Assert.Contains("active", result.WhereParameters);
    }

    [Fact]
    public void BuildTemporalExtentQuery_WithSpatialFilter_AppendsSpatialPredicate()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x01, 0x00, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326)
        };

        var result = _builder.BuildTemporalExtentQuery(TestLayerId, "name", TemporalPropertyType.DateTime, query);

        Assert.Contains("ST_Intersects(", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildDateBinsQuery_SubSecondFixedInterval_ThrowsArgumentOutOfRange()
    {
        var dateBin = new DateBinDefinition
        {
            BinField = "name",
            FixedInterval = TimeSpan.FromMilliseconds(500)
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => _builder.BuildDateBinsQuery(TestLayerId, new FeatureQuery(), dateBin));
    }

    [Fact]
    public void BuildBinsQuery_NonFiniteIntervalStart_ThrowsArgumentOutOfRange()
    {
        var bin = new BinDefinition
        {
            Type = BinType.FixedInterval,
            Field = "area",
            IntervalStart = double.PositiveInfinity,
            IntervalSize = 10
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => _builder.BuildBinsQuery(TestLayerId, new FeatureQuery(), bin));
    }

    [Fact]
    public void BuildTopFeaturesCountQuery_CastsAggregateToBigInt()
    {
        var query = new FeatureQuery
        {
            TopFilter = new TopFilter
            {
                GroupByFields = ImmutableArray.Create("type"),
                TopCount = 3,
                OrderByFields = ImmutableArray.Create(OrderByClause.Desc("area"))
            }
        };

        var result = _builder.BuildTopFeaturesCountQuery(TestLayerId, query);

        Assert.Contains("SELECT CAST(COALESCE(SUM(LEAST(sub.cnt, 3)), 0) AS BIGINT)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("GROUP BY \"type\"", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildTopFeaturesQuery_WithOffsetAndLimit_EmitsTiebreakerOuterOrderAndPagination()
    {
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"type\" = @p0", new object?[] { "residential" }),
            TopFilter = CreateTopFilter(OrderByClause.Desc("area")),
            Offset = 10,
            Limit = 6
        };
        var result = _builder.BuildTopFeaturesQuery(TestLayerId, query);

        Assert.Contains("AND (\"type\" = $1)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"area\" DESC, \"id\" ASC) AS rn", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY ranked.rn, ranked.\"id\" LIMIT $2 OFFSET $3", result.Sql, StringComparison.Ordinal);
        Assert.Equal(new object[] { "residential", 6, 10 }, result.WhereParameters);
    }

    [Fact]
    public void BuildTopFeaturesQuery_OrderedByObjectId_DoesNotDuplicateObjectIdTiebreaker()
    {
        var result = _builder.BuildTopFeaturesQuery(
            TestLayerId,
            new FeatureQuery { TopFilter = CreateTopFilter(OrderByClause.Desc("id")) });

        Assert.Contains("ORDER BY \"id\" DESC) AS rn", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\" DESC, \"id\" ASC", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildTopFeaturesQuery_WithoutPaging_EmitsWindowTiebreakerWithoutOuterOrderOrPagination()
    {
        var result = _builder.BuildTopFeaturesQuery(
            TestLayerId,
            new FeatureQuery { TopFilter = CreateTopFilter(OrderByClause.Desc("area")) });

        Assert.Contains("ORDER BY \"area\" DESC, \"id\" ASC) AS rn", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY ranked.rn", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("OFFSET", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelectQuery_WithOrderByNullOrdering_EmitsNullsFirstAndNullsLast()
    {
        ImmutableArray<OrderByClause> orderBy = [OrderByClause.Asc("area") with { NullOrdering = NullOrdering.NullsFirst }, OrderByClause.Desc("name") with { NullOrdering = NullOrdering.NullsLast }, OrderByClause.Asc("type")];
        var result = _builder.BuildSelectQuery(TestLayerId, new FeatureQuery { OrderBy = orderBy });
        Assert.Contains("ORDER BY \"area\" ASC NULLS FIRST, \"name\" DESC NULLS LAST, \"type\" ASC", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatisticsQuery_WithOrderByNullOrdering_EmitsNullsFirstAndNullsLast()
    {
        var stat = new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "area", OutStatisticFieldName = "total_area" };
        var result = _builder.BuildStatisticsQuery(TestLayerId, new FeatureQuery { GroupByFields = ["type"], OutStatistics = [stat], OrderBy = [OrderByClause.Asc("total_area") with { NullOrdering = NullOrdering.NullsFirst }] });
        Assert.Contains("ORDER BY \"total_area\" ASC NULLS FIRST", result.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildObjectIdsQuery_ExecutedWithExplicitNullOrdering_PlacesNullRowsAsRequested()
    {
        using var connection = new global::DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE parcels (id BIGINT, area DOUBLE); INSERT INTO parcels VALUES (1, 10.0), (2, NULL), (3, 5.0);";
        command.ExecuteNonQuery();
        (OrderByClause Order, long[] Expected)[] cases =
        [
            (OrderByClause.Asc("area") with { NullOrdering = NullOrdering.NullsFirst }, [2, 3, 1]),
            (OrderByClause.Asc("area") with { NullOrdering = NullOrdering.NullsLast }, [3, 1, 2]),
            (OrderByClause.Desc("area") with { NullOrdering = NullOrdering.NullsFirst }, [2, 1, 3]),
            (OrderByClause.Desc("area") with { NullOrdering = NullOrdering.NullsLast }, [1, 3, 2]),
        ];
        foreach (var (order, expected) in cases)
        {
            command.CommandText = _builder.BuildObjectIdsQuery(TestLayerId, new FeatureQuery { OrderBy = [order, OrderByClause.Asc("id")] }).Sql;
            using var reader = command.ExecuteReader();
            var ids = new List<long>();
            while (reader.Read())
            {
                ids.Add(reader.GetInt64(0));
            }
            Assert.Equal(expected, ids);
        }
    }

    [Theory]
    [InlineData("id = 1", "\"id\" = $1", 1)]
    [InlineData("ID = 42", "\"id\" = $1", 42)]
    [InlineData("id > 10", "\"id\" > $1", 10)]
    [InlineData("id IS NULL", "\"id\" IS NULL", null)]
    [InlineData("ID IS NOT NULL", "\"id\" IS NOT NULL", null)]
    public void BuildSelectQuery_WhereReferencesObjectIdColumn_GeneratesExpectedPredicate(string where, string expectedSql, int? expectedParam)
    {
        var result = _builder.BuildSelectQuery(TestLayerId, new FeatureQuery { Where = where });
        Assert.Contains(expectedSql, result.Sql, StringComparison.Ordinal);
        Assert.Equal<object>(expectedParam is { } p ? [(decimal)p] : [], result.WhereParameters);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("ID")]
    public void BuildSelectQuery_TextSearchTargetingObjectIdColumn_CastsObjectIdColumnToVarchar(string field)
    {
        var search = new FeatureTextSearch([field], [[new FeatureSearchTerm("42", false)]]);
        var result = _builder.BuildSelectQuery(TestLayerId, new FeatureQuery { TextSearch = search });
        Assert.Contains("STRPOS(LOWER(CAST(\"id\" AS VARCHAR)), LOWER($1))", result.Sql, StringComparison.Ordinal);
        Assert.Equal<object>(["42"], result.WhereParameters);
    }

    [Theory]
    [InlineData("nonexistent")]
    [InlineData("geom")]
    public void BuildSelectQuery_TextSearchTargetingDisallowedField_ThrowsArgumentException(string field)
    {
        var search = new FeatureTextSearch([field], [[new FeatureSearchTerm("42", false)]]);
        var ex = Assert.Throws<ArgumentException>(() => _builder.BuildSelectQuery(TestLayerId, new FeatureQuery { TextSearch = search }));
        Assert.Contains("not declared on layer", ex.Message, StringComparison.Ordinal);
    }

    private static TopFilter CreateTopFilter(OrderByClause orderBy) => new()
    {
        GroupByFields = ImmutableArray.Create("type"),
        TopCount = 2,
        OrderByFields = ImmutableArray.Create(orderBy)
    };
}
