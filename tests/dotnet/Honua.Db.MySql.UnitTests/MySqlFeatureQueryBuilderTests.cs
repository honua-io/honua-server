// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.TestKit.Attributes;

namespace Honua.Db.MySql.Tests;

public class MySqlFeatureQueryBuilderTests
{
    private const int LayerId = 1;
    private readonly MySqlFeatureQueryBuilder _builder;

    public MySqlFeatureQueryBuilderTests()
    {
        _builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([CreateParcelsMapping()]));
    }

    private static MySqlLayerMapping CreateParcelsMapping() => new()
    {
        LayerId = LayerId,
        TableName = "parcels",
        SchemaName = "honua",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        AttributeColumns = ["name", "area", "type"],
        GeometryType = GeometryType.Polygon
    };

    [global::Xunit.Trait("Tier", "Fast")]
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
        var result = _builder.BuildSelectQuery(LayerId, query);
        Assert.Contains("LOCATE(", result.Sql, StringComparison.Ordinal);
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
        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { AfterFeatureId = 41, Limit = 10 });

        Assert.Matches(@"WHERE .* > .* ORDER BY ", result.Sql.ReplaceLineEndings(" "));
        Assert.Contains(41L, result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DefaultQuery_QuotesIdentifiersAndProjectsAttributes()
    {
        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery());

        // Default flavor is Mysql, so the axis-order=long-lat option is emitted on ST_AsWKB to
        // force canonical X/Y WKB on geographic SRSes regardless of the SRS-defined axis order.
        Assert.Contains("SELECT `id`, ST_AsWKB(`geom`, 'axis-order=long-lat')", result.Sql, StringComparison.Ordinal);
        Assert.Contains("`name`, `area`, `type`", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM `honua`.`parcels`", result.Sql, StringComparison.Ordinal);
        Assert.Contains("WHERE 1=1", result.Sql, StringComparison.Ordinal);
        Assert.Empty(result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithOutFields_OnlyProjectsRequestedColumns()
    {
        var query = new FeatureQuery
        {
            OutFields = ImmutableArray.Create("name", "area")
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("`name`, `area`", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`type`", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ExcludeAttributes_OmitsAttributeColumns()
    {
        var query = new FeatureQuery { ExcludeAttributes = true };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.DoesNotContain("`name`", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`area`", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`type`", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_EmptyOutFields_OmitsAttributeColumns()
    {
        var defaults = _builder.BuildSelectQuery(LayerId, new FeatureQuery());
        Assert.Contains("`name`", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("`area`", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("`type`", defaults.Sql, StringComparison.Ordinal);

        var unset = _builder.BuildSelectQuery(LayerId, new FeatureQuery { OutFields = default(ImmutableArray<string>) });
        Assert.Contains("`name`", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("`area`", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("`type`", unset.Sql, StringComparison.Ordinal);

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { OutFields = ImmutableArray<string>.Empty });

        Assert.DoesNotContain("`name`", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`area`", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`type`", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithPagination_GeneratesNamedLimitOffsetParameters()
    {
        var query = new FeatureQuery { Limit = 10, Offset = 20 };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ORDER BY `id` ASC", result.Sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT @p0", result.Sql, StringComparison.Ordinal);
        Assert.Contains("OFFSET @p1", result.Sql, StringComparison.Ordinal);
        Assert.Equal(10, result.WhereParameters[0]);
        Assert.Equal(20, result.WhereParameters[1]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_PagedOrderBy_PreservesCallerSortAndAppendsPrimaryKeyTiebreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Desc("name")),
            Limit = 10
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ORDER BY `name` DESC, `id` ASC", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OrderByPrimaryKey_DoesNotDuplicateTiebreaker()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("id")),
            Limit = 10
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ORDER BY `id` ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`id` ASC, `id` ASC", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_Distinct_ProjectsAttributeTuplesAndOrdersThemWhenPaging()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ImmutableArray.Create("type"),
            Limit = 4
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("SELECT DISTINCT 0 AS `id`, NULL AS geometry, `type`", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY `type` ASC", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ORDER BY `id`", result.Sql, StringComparison.Ordinal);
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

        var result = _builder.BuildCountQuery(LayerId, query);

        Assert.Contains("SELECT COUNT(*) FROM (SELECT DISTINCT `name` FROM `honua`.`parcels` WHERE 1=1) AS distinct_values", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithObjectIds_GeneratesInClause()
    {
        var query = new FeatureQuery
        {
            ObjectIds = ImmutableArray.Create(1L, 2L, 3L)
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("`id` IN (@p0, @p1, @p2)", result.Sql, StringComparison.Ordinal);
        Assert.Equal(3, result.WhereParameters.Count);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithSqlFilter_RenumbersEmbeddedParameters()
    {
        var fragment = new SqlFragment("`name` = @p0", new object?[] { "Acme" });
        var query = new FeatureQuery { SqlFilter = fragment, Limit = 5 };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("AND (`name` = @p0)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT @p1", result.Sql, StringComparison.Ordinal);
        Assert.Equal("Acme", result.WhereParameters[0]);
        Assert.Equal(5, result.WhereParameters[1]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithWhereClause_ParameterizesComparison()
    {
        var query = new FeatureQuery { Where = "type = 'commercial'" };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("AND (`type` = @p0)", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
        Assert.Equal("commercial", result.WhereParameters[0]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("missing_field = 1")]
    [InlineData("missing_field IS NULL")]
    [InlineData("name = 'x' AND missing_field = 2")]
    public void BuildSelectQuery_WhereReferencesUnknownField_ThrowsArgumentException(string whereClause)
    {
        // Without layer-aware validation, an unknown field ("missing_field") would be
        // emitted as `\`missing_field\` = ...` and only fail at MySQL with a DbException —
        // the data-access layer wraps that as InvalidOperationException, which protocol
        // adapters map to HTTP 500. Throw ArgumentException up front so the request
        // surfaces as a client error (HTTP 400).
        var query = new FeatureQuery { Where = whereClause };

        var ex = Assert.Throws<ArgumentException>(() => _builder.BuildSelectQuery(LayerId, query));
        Assert.Contains("missing_field", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereReferencesPrimaryKey_DoesNotThrow()
    {
        // The primary-key column ("id") is implicit in the layer mapping rather than the
        // attribute list, but it is a legitimate WHERE target. Confirm the validation
        // does not over-reject it.
        var query = new FeatureQuery { Where = "id = 42" };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("AND (`id` = @p0)", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereReferencesGeometryColumn_DoesNotThrow()
    {
        // The geometry column is similarly implicit in the mapping; predicates such as
        // `geom IS NOT NULL` are valid WHERE targets and must not be rejected.
        var query = new FeatureQuery { Where = "geom IS NOT NULL" };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("`geom` IS NOT NULL", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("start_and_end = 1")]   // 'and' embedded between underscores
    [InlineData("and_flag = 1")]         // 'and' as a leading token
    [InlineData("end_and = 1")]          // 'and' as a trailing token
    public void BuildSelectQuery_WithUnderscoreIdentifierContainingAnd_ParsesAsSingleField(string whereClause)
    {
        // The WHERE splitter treats AND as a logical operator only when adjacent characters
        // are not part of an identifier. Underscore is a legal MySQL identifier character so
        // it must NOT split tokens — otherwise valid columns like start_and_end or and_flag
        // get rejected as malformed expressions before SQL generation.
        // We register the column on the layer mapping so the splitter has a concrete identifier
        // to recover; the SQL itself just needs a single AND-joined clause for the comparison.
        var fieldName = whereClause.Split(' ')[0];
        var mapping = new MySqlLayerMapping
        {
            LayerId = 200,
            TableName = "events",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = [fieldName],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var query = new FeatureQuery { Where = whereClause };
        var result = builder.BuildSelectQuery(200, query);

        Assert.Contains($"AND (`{fieldName}` = @p0)", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithGeoServicesEwkb_BindsPlainWkb()
    {
        var ewkb = CreateEwkbPointXy();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: 4326)
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        var boundWkb = Assert.IsType<byte[]>(Assert.Single(result.WhereParameters));
        var typeWord = BinaryPrimitives.ReadUInt32LittleEndian(boundWkb.AsSpan(1, sizeof(uint)));
        Assert.Equal(0u, typeWord & 0x20000000u);
        Assert.Equal(1u, typeWord);
        Assert.Equal(ewkb.AsSpan(9).ToArray(), boundWkb.AsSpan(5).ToArray());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithZmDimensionedEwkb_RejectsRatherThanBindingUnparseableWkb()
    {
        var ewkb = CreateEwkbPointZm();
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: 4326)
        };

        var exception = Assert.Throws<NotSupportedException>(() => _builder.BuildSelectQuery(LayerId, query));

        Assert.Contains("2D-only", exception.Message, StringComparison.Ordinal);
    }

    private static byte[] CreateEwkbPointXy()
    {
        var ewkb = new byte[1 + sizeof(uint) + sizeof(uint) + (2 * sizeof(double))];
        ewkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1), 0x20000001u);
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(5), 4326u);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(9), -122.25);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(17), 37.75);
        return ewkb;
    }

    private static byte[] CreateEwkbPointZm()
    {
        var ewkb = new byte[1 + sizeof(uint) + sizeof(uint) + (4 * sizeof(double))];
        ewkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1), 0xE0000001u);
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(5), 4326u);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(9), -122.25);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(17), 37.75);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(25), 150.5);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(33), 42.25);
        return ewkb;
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WhereClauseChainingMultipleUnderscoreFields_SplitsOnLogicalAndOnly()
    {
        // Combine an embedded-and identifier with a logical AND to confirm the splitter
        // distinguishes them: only the standalone AND should separate the comparisons.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 201,
            TableName = "events",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["start_and_end", "name"],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var query = new FeatureQuery { Where = "start_and_end = 1 AND name = 'x'" };
        var result = builder.BuildSelectQuery(201, query);

        Assert.Contains("`start_and_end` = @p0", result.Sql, StringComparison.Ordinal);
        Assert.Contains("`name` = @p1", result.Sql, StringComparison.Ordinal);
        Assert.Equal(2, result.WhereParameters.Count);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithIntersectsSpatialFilter_AddsMbrAndStIntersectsClauses()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x02, 0x03],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326)
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("MBRIntersects(`geom`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_Intersects(`geom`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'))", result.Sql, StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_GeographicEnvelopeWiderThanHalfTheWorld_BindsTwoHalves()
    {
        var query = new FeatureQuery { SpatialFilter = CreateEnvelopeFilter(BoundingBox.Create(-180, -90, 2.8125, 90)) };

        var result = _builder.BuildSelectQuery(LayerId, query);

        var wkb = Assert.IsType<byte[]>(Assert.Single(result.WhereParameters));
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(5)));
        Assert.Equal(new[] { -180d, -90d, -88.59375d, 90d }, RingBounds(wkb, polygonOffset: 9));
        Assert.Equal(new[] { -88.59375d, -90d, 2.8125d, 90d }, RingBounds(wkb, polygonOffset: 9 + 93));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_GeographicEnvelopeOfHalfTheWorld_BindsTheFilterUnchanged()
    {
        var filter = CreateEnvelopeFilter(BoundingBox.Create(-180, -90, 0, 90));

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });

        Assert.Equal(filter.Geometry, Assert.IsType<byte[]>(Assert.Single(result.WhereParameters)));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_GeographicEnvelopeIntersects_TestsBoxOnPlanarCoordinates()
    {
        var envelope = CreateEnvelopeFilter(BoundingBox.Create(-125, 25, -65, 50)) with { AllowEnvelopeOnly = false };
        var query = new FeatureQuery { SpatialFilter = envelope };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains(
            "MBRIntersects(`geom`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat')) AND ST_Intersects(ST_SRID(`geom`, 0), ST_SRID(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), 0))",
            result.Sql,
            StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_GeographicEnvelopeIntersectsOnMariaDb_KeepsNativeIntersects()
    {
        var builder = new MySqlFeatureQueryBuilder(
            new MySqlLayerMappingRegistry([CreateParcelsMapping()]), MySqlEngineFlavor.MariaDb);
        var envelope = CreateEnvelopeFilter(BoundingBox.Create(-125, 25, -65, 50)) with { AllowEnvelopeOnly = false };

        var result = builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = envelope });

        Assert.Contains("ST_Intersects(`geom`, ST_GeomFromWKB(@p0, 4326))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_SRID(", result.Sql, StringComparison.Ordinal);
    }

    private static SpatialFilter CreateEnvelopeFilter(BoundingBox envelope)
        => SpatialFilter.Create(
            geometry: [0x01],
            spatialRelationship: SpatialRelationship.Intersects,
            srid: 4326,
            isSimpleEnvelope: true,
            allowEnvelopeOnly: true,
            envelopeMinX: envelope.MinX,
            envelopeMinY: envelope.MinY,
            envelopeMaxX: envelope.MaxX,
            envelopeMaxY: envelope.MaxY);

    private static double[] RingBounds(byte[] wkb, int polygonOffset)
    {
        var firstOrdinate = polygonOffset + 13;
        var minX = BinaryPrimitives.ReadDoubleLittleEndian(wkb.AsSpan(firstOrdinate));
        var minY = BinaryPrimitives.ReadDoubleLittleEndian(wkb.AsSpan(firstOrdinate + 8));
        var maxX = BinaryPrimitives.ReadDoubleLittleEndian(wkb.AsSpan(firstOrdinate + 16));
        var maxY = BinaryPrimitives.ReadDoubleLittleEndian(wkb.AsSpan(firstOrdinate + 40));
        return [minX, minY, maxX, maxY];
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithEnvelopeIntersects_UsesMbrOnly()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01],
                spatialRelationship: SpatialRelationship.EnvelopeIntersects,
                srid: 4326)
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("MBRIntersects(`geom`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Intersects", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_EnvelopeOnlyIntersectsOnPointLayer_UsesMbrOnly()
    {
        // Adapter-marked envelope windowing (IsSimpleEnvelope + AllowEnvelopeOnly, e.g. an
        // OGC tile viewport bbox) on a point layer must use the MBR predicate alone: MBR vs
        // point is the exact envelope-window semantic, and MySQL geographic SRSes treat a
        // pole-touching whole-hemisphere envelope ring as invalid so ST_Intersects would
        // silently match zero rows.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 2,
            TableName = "parcels_points",
            SchemaName = "honua",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x02, 0x03],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                allowEnvelopeOnly: true,
                envelopeMinX: -180,
                envelopeMinY: -90,
                envelopeMaxX: 0,
                envelopeMaxY: 90)
        };

        var result = builder.BuildSelectQuery(2, query);

        Assert.Contains("MBRIntersects(`geom`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Intersects", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_EnvelopeOnlyIntersectsOnMultiPointLayer_KeepsExactIntersects()
    {
        // The shortcut is exact only for single points. A MultiPoint's bounding rectangle can
        // overlap the window while none of its constituent points do (two points straddling a
        // small bbox), so MBRIntersects alone would over-match. Mirrors the Postgres gate,
        // which is likewise GeometryType.Point-only.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 3,
            TableName = "parcels_multipoints",
            SchemaName = "honua",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.MultiPoint
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x02, 0x03],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                allowEnvelopeOnly: true,
                envelopeMinX: -180,
                envelopeMinY: -90,
                envelopeMaxX: 0,
                envelopeMaxY: 90)
        };

        var result = builder.BuildSelectQuery(3, query);

        Assert.Contains("ST_Intersects", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_EnvelopeOnlyIntersectsOnPolygonLayer_KeepsExactIntersects()
    {
        // The envelope-only shortcut is point-layer-only (mirrors the Postgres builder's
        // CanUseEnvelopeOnlyPointIntersects): for polygon layers MBR-vs-MBR over-matches,
        // so the exact ST_Intersects refinement must stay.
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x02, 0x03],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                allowEnvelopeOnly: true,
                envelopeMinX: -180,
                envelopeMinY: -90,
                envelopeMaxX: 0,
                envelopeMaxY: 90)
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ST_Intersects", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithinFilter_LeadsWithFilterGeometry()
    {
        // GSR esriSpatialRelWithin = filter geometry is within feature geometry, so the filter
        // geometry must be the FIRST operand: ST_Within(filter, feature). Leading with the
        // feature column inverts the relationship and returns the wrong set.
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x02, 0x03],
                spatialRelationship: SpatialRelationship.Within,
                srid: 4326)
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ST_Within(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), `geom`)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Within(`geom`", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_ContainsFilter_LeadsWithFilterGeometry()
    {
        // GSR esriSpatialRelContains = filter geometry contains feature geometry: the filter
        // geometry must be the FIRST operand, ST_Contains(filter, feature).
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01, 0x02, 0x03],
                spatialRelationship: SpatialRelationship.Contains,
                srid: 4326)
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ST_Contains(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), `geom`)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Contains(`geom`", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_CrossSridFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 3857)
        };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildSelectQuery(LayerId, query));
        Assert.Contains("Cross-SRID", ex.Message, StringComparison.Ordinal);
        Assert.Contains("4326", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_NearestNeighborFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateKnnFilter([0x01], count: 5, srid: 4326)
        };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildSelectQuery(LayerId, query));
        Assert.Contains("Nearest-neighbor", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_OutputSridDifferentFromLayer_ThrowsNotSupported()
    {
        var query = new FeatureQuery { OutputSrid = 3857 };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildSelectQuery(LayerId, query));
        Assert.Contains("Output SRID", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DistanceFilter_OnPolygonLayer_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([0x01], distance: 100, srid: 4326)
        };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildSelectQuery(LayerId, query));
        Assert.Contains("point layers", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(3857)]
    [InlineData(2154)]
    [InlineData(4269)]
    public void BuildSelectQuery_DistanceFilter_NonGeographicLayerSrid_ThrowsNotSupported(int layerSrid)
    {
        // ST_Distance_Sphere is documented for EPSG:4326 / SRID 0 only. Projected SRSes
        // (3857/2154) raise ER_INVALID_GIS_DATA at the engine; other geographic SRSes
        // (NAD83 = 4269) compute against a different mean radius, so the provider
        // rejects them up front with a descriptive NotSupportedException. Restricted to
        // a Point layer here so the upstream point-only guard does not short-circuit
        // the SRID check we are exercising.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 300,
            TableName = "stations",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = layerSrid,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([0x01], distance: 100, srid: layerSrid)
        };

        var ex = Assert.Throws<NotSupportedException>(() => builder.BuildSelectQuery(300, query));
        Assert.Contains("EPSG:4326 or SRID 0", ex.Message, StringComparison.Ordinal);
        Assert.Contains(layerSrid.ToString(CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DistanceFilter_Srid0PointLayer_EmitsStDistanceSphere()
    {
        // SRID 0 (Cartesian, no SRS) is the second SRID MySQL ST_Distance_Sphere documents
        // as accepted; the function treats the X/Y coordinates as longitude/latitude on
        // the default sphere. Verify the provider lets this case through to the engine
        // instead of rejecting it alongside projected SRSes.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 301,
            TableName = "stations",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 0,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([0x01], distance: 100, srid: 0)
        };

        var result = builder.BuildSelectQuery(301, query);

        Assert.Contains("ST_Distance_Sphere", result.Sql, StringComparison.Ordinal);
        Assert.Contains("6371008.8", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DistanceFilter_Wgs84PointLayer_UsesEllipsoidalStDistance()
    {
        // A mean-radius sphere is about 0.36% short of the WGS 84 spheroid for 1° of
        // longitude at 60°N. MySQL ST_Distance is the host ellipsoid function.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 302,
            TableName = "stations",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([0x01], distance: 1000, srid: 4326)
        };

        var result = builder.BuildSelectQuery(302, query);

        Assert.Contains("ST_Distance(", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Distance_Sphere", result.Sql, StringComparison.Ordinal);
        Assert.Contains(1000.0, result.WhereParameters.OfType<double>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_DistanceFilter_MariaDbWgs84PointLayer_KeepsSphereFallbackVisible()
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = 303,
            TableName = "stations",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(
            new MySqlLayerMappingRegistry([mapping]),
            MySqlEngineFlavor.MariaDb);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.CreateDistanceFilter([0x01], distance: 1000, srid: 4326)
        };

        var result = builder.BuildSelectQuery(303, query);

        Assert.Contains("ST_Distance_Sphere(", result.Sql, StringComparison.Ordinal);
        Assert.Contains("6371008.8", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_TemporalFilter_ThrowsNotSupported()
    {
        // datetime / temporal predicates from OGC API Features, STAC, OData-time arrive
        // on FeatureQuery.TemporalFilter. The slice does not generate temporal SQL, so
        // surface NotSupportedException eagerly to avoid silently dropping the filter.
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture),
                End = DateTimeOffset.Parse("2024-12-31T23:59:59Z", CultureInfo.InvariantCulture)
            }
        };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildSelectQuery(LayerId, query));
        Assert.Contains("Temporal filters", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_TemporalFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = DateTimeOffset.Parse("2024-01-01T00:00:00Z", CultureInfo.InvariantCulture)
            }
        };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildCountQuery(LayerId, query));
        Assert.Contains("Temporal filters", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_TemporalFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.Date,
                End = DateTimeOffset.Parse("2024-12-31T00:00:00Z", CultureInfo.InvariantCulture)
            }
        };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildExtentQuery(LayerId, query));
        Assert.Contains("Temporal filters", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsQuery_TemporalFilter_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = DateTimeOffset.Parse("2024-06-01T00:00:00Z", CultureInfo.InvariantCulture)
            }
        };

        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildObjectIdsQuery(LayerId, query));
        Assert.Contains("Temporal filters", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountQuery_GeneratesCorrectSql()
    {
        var result = _builder.BuildCountQuery(LayerId, new FeatureQuery());

        Assert.Contains("SELECT COUNT(*) FROM `honua`.`parcels` WHERE 1=1", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_PolygonLayer_UsesEnvelopeWithCartesianStSridZero()
    {
        var result = _builder.BuildExtentQuery(LayerId, new FeatureQuery());

        Assert.Contains("ST_PointN(ST_ExteriorRing(ST_Envelope(ST_SRID(`geom`, 0))), 1)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_PointN(ST_ExteriorRing(ST_Envelope(ST_SRID(`geom`, 0))), 3)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM `honua`.`parcels`", result.Sql, StringComparison.Ordinal);
        Assert.Contains("`geom` IS NOT NULL", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_MultiPolygonLayer_UsesEnvelopePattern()
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = 42,
            TableName = "regions",
            GeometryColumn = "shape",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.MultiPolygon
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var result = builder.BuildExtentQuery(42, new FeatureQuery());

        Assert.Contains("ST_PointN(ST_ExteriorRing(ST_Envelope(ST_SRID(`shape`, 0))), 1)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("ST_PointN(ST_ExteriorRing(ST_Envelope(ST_SRID(`shape`, 0))), 3)", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_SRV_DB_018_MySql4326PointUsesLongitudeLatitude()
    {
        var pointMapping = new MySqlLayerMapping
        {
            LayerId = 99,
            TableName = "stations",
            GeometryColumn = "loc",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Point
        };
        var registry = new MySqlLayerMappingRegistry([pointMapping]);
        var builder = new MySqlFeatureQueryBuilder(registry);

        var result = builder.BuildExtentQuery(99, new FeatureQuery());

        Assert.Contains("MIN(ST_Longitude(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_Latitude(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_X(`loc`)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_SRID(`loc`, 0)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Envelope", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_SRV_DB_018_MariaDb4326PointKeepsStoredAxisAccessors()
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = 100,
            TableName = "stations",
            GeometryColumn = "loc",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Point
        };
        var builder = new MySqlFeatureQueryBuilder(
            new MySqlLayerMappingRegistry([mapping]), MySqlEngineFlavor.MariaDb);

        var result = builder.BuildExtentQuery(100, new FeatureQuery());

        Assert.Contains("MIN(ST_X(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_Y(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Longitude", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildExtentQuery_SRV_DB_018_MySql4269PointUsesLongitudeLatitude()
    {
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([
            PointMapping(101, 4269)
        ]));

        var result = builder.BuildExtentQuery(101, new FeatureQuery());

        Assert.Contains("MIN(ST_Longitude(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_Latitude(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_X(`loc`)", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildExtentQuery_SRV_DB_018_MySql3857PointKeepsStoredAxisAccessors()
    {
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([
            PointMapping(102, 3857)
        ]));

        var result = builder.BuildExtentQuery(102, new FeatureQuery());

        Assert.Contains("MIN(ST_X(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_Y(`loc`))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Longitude", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildExtentQuery_SRV_DB_018_MySql4326PolygonEnvelopeUsesLongitudeLatitude()
    {
        var result = _builder.BuildExtentQuery(LayerId, new FeatureQuery());

        Assert.Contains("MIN(ST_Longitude(ST_SRID(ST_PointN(ST_ExteriorRing(ST_Envelope(ST_SRID(`geom`, 0))), 1), 4326)))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_Latitude(ST_SRID(ST_PointN(ST_ExteriorRing(ST_Envelope(ST_SRID(`geom`, 0))), 3), 4326)))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_X(", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Y(", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildExtentQuery_SRV_DB_018_MariaDb4326PolygonKeepsStoredAxisAccessors()
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = 103,
            TableName = "parcels",
            SchemaName = "honua",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Polygon
        };
        var builder = new MySqlFeatureQueryBuilder(
            new MySqlLayerMappingRegistry([mapping]), MySqlEngineFlavor.MariaDb);

        var result = builder.BuildExtentQuery(103, new FeatureQuery());

        Assert.Contains("MIN(ST_X(ST_PointN(ST_ExteriorRing(ST_Envelope(`geom`)), 1)))", result.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(ST_Y(ST_PointN(ST_ExteriorRing(ST_Envelope(`geom`)), 3)))", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_SRID(", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ST_Longitude", result.Sql, StringComparison.Ordinal);
    }

    private static MySqlLayerMapping PointMapping(int layerId, int srid) => new()
    {
        LayerId = layerId,
        TableName = "stations",
        GeometryColumn = "loc",
        PrimaryKeyColumn = "id",
        Srid = srid,
        AttributeColumns = ["name"],
        GeometryType = GeometryType.Point
    };

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(GeometryType.MultiPoint)]
    [InlineData(GeometryType.LineString)]
    [InlineData(GeometryType.MultiLineString)]
    [InlineData(GeometryType.GeometryCollection)]
    [InlineData(GeometryType.None)]
    public void BuildExtentQuery_UnsupportedGeometryType_ThrowsNotSupported(GeometryType geometryType)
    {
        // ST_X is point-only and ST_Envelope of a degenerate (vertical/horizontal) line
        // returns a LineString — both break the per-row extent pattern. The slice rejects
        // these geometry types instead of emitting SQL that fails at runtime on MySQL or
        // produces NULL extents on MariaDB.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 7,
            TableName = "items",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = geometryType
        };
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([mapping]));

        var ex = Assert.Throws<NotSupportedException>(() => builder.BuildExtentQuery(7, new FeatureQuery()));
        Assert.Contains(geometryType.ToString(), ex.Message, StringComparison.Ordinal);
        Assert.Contains("Point, Polygon, MultiPolygon", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentQuery_WithSpatialFilter_AppendsSpatialClause()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326)
        };

        var result = _builder.BuildExtentQuery(LayerId, query);

        Assert.Contains("MBRIntersects(`geom`, ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'))", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsQuery_GeneratesCorrectSql()
    {
        var result = _builder.BuildObjectIdsQuery(LayerId, new FeatureQuery());

        Assert.Contains("SELECT `id` FROM `honua`.`parcels`", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithOrderBy_QuotesFields()
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause("name", ascending: true))
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ORDER BY `name` ASC", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("eo:cloud_cover")]
    [InlineData("owner.name")]
    [InlineData("cloud-cover")]
    public void BuildSelectQuery_WithExtendedOrderByField_QuotesSingleIdentifier(string field)
    {
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([
            new MySqlLayerMapping
            {
                LayerId = LayerId,
                TableName = "parcels",
                SchemaName = "honua",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = 4326,
                AttributeColumns = [field],
                GeometryType = GeometryType.Polygon
            }
        ]));
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc(field))
        };

        var result = builder.BuildSelectQuery(LayerId, query);

        Assert.Contains($"ORDER BY `{field}` ASC", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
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

        Assert.Throws<ArgumentException>(() => _builder.BuildSelectQuery(LayerId, query));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectGmlQuery_ThrowsNotSupported()
    {
        var ex = Assert.Throws<NotSupportedException>(
            () => _builder.BuildSelectGmlQuery(LayerId, new FeatureQuery()));
        Assert.Contains("BuildSelectGmlQuery", ex.Message, StringComparison.Ordinal);
        Assert.Contains("MySQL/MariaDB", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildStatisticsQuery_ThrowsNotSupported()
    {
        var ex = Assert.Throws<NotSupportedException>(
            () => _builder.BuildStatisticsQuery(LayerId, new FeatureQuery()));
        Assert.Contains("BuildStatisticsQuery", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildMvtTileQuery_ThrowsNotSupported()
    {
        var ex = Assert.Throws<NotSupportedException>(() => _builder.BuildMvtTileQuery(
            LayerId, 0, 0, 0, null,
            new TileOptions(),
            new TileLimits()));
        Assert.Contains("MySQL/MariaDB", ex.Message, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void Constructor_NullRegistry_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new MySqlFeatureQueryBuilder(null!));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_UnregisteredLayer_Throws()
    {
        Assert.Throws<KeyNotFoundException>(() => _builder.BuildSelectQuery(999, new FeatureQuery()));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_MariaDbFlavor_OmitsAxisOrderOptionOnAsWkb()
    {
        // MariaDB does not support the third axis-order argument on ST_AsWKB / ST_GeomFromWKB.
        // It also does not enforce SRS-based axis order, so WKB-natural X/Y matches the
        // canonical Honua contract without the option. Emitting the 3-arg form on MariaDB
        // would fail at runtime, so the slice gates the option behind the engine flavor.
        var mapping = new MySqlLayerMapping
        {
            LayerId = 11,
            TableName = "parcels",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Polygon
        };
        var builder = new MySqlFeatureQueryBuilder(
            new MySqlLayerMappingRegistry([mapping]),
            MySqlEngineFlavor.MariaDb);

        var result = builder.BuildSelectQuery(11, new FeatureQuery());

        Assert.Contains("ST_AsWKB(`geom`)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("axis-order", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithPaginationAndNoOrderBy_InjectsPrimaryKeyOrder()
    {
        // SQL row order is unspecified without ORDER BY; LIMIT/OFFSET on top of an unordered
        // result set lets pages repeat or skip rows. The builder injects an ascending sort on
        // the configured primary key column whenever LIMIT or OFFSET is set without a
        // caller-supplied OrderBy. This covers BuildSelectQuery, BuildObjectIdsQuery, and
        // every store path that flows through them (QueryAsync, QueryPageAsync, streaming).
        var query = new FeatureQuery { Limit = 10 };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ORDER BY `id` ASC LIMIT @p0", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithOffsetOnly_EmitsSentinelLimitBeforeOffset()
    {
        // MySQL pagination syntax requires LIMIT before OFFSET — bare OFFSET is a syntax
        // error. OData $skip without $top maps to Offset without Limit, so the builder must
        // emit a valid statement on this shape. Per the MySQL reference, the canonical "skip
        // N, take all remaining" idiom is `LIMIT 18446744073709551615 OFFSET N`.
        var query = new FeatureQuery { Offset = 50 };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains(
            "ORDER BY `id` ASC LIMIT 18446744073709551615 OFFSET @p0",
            result.Sql,
            StringComparison.Ordinal);
        Assert.Single(result.WhereParameters);
        Assert.Equal(50, result.WhereParameters[0]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_NoPaginationAndNoOrderBy_OmitsOrderBy()
    {
        // Unpaginated reads materialise the entire result set; the caller is responsible for
        // any stable ordering. Don't inject ORDER BY here — it would force a sort the caller
        // didn't ask for and add cost on hot non-paginated paths.
        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery());

        Assert.DoesNotContain("ORDER BY", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithLimitAndOffset_EmitsLimitBeforeOffset()
    {
        var query = new FeatureQuery { Limit = 10, Offset = 20 };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains(
            "LIMIT @p0 OFFSET @p1",
            result.Sql,
            StringComparison.Ordinal);
        Assert.Equal(2, result.WhereParameters.Count);
        Assert.Equal(10, result.WhereParameters[0]);
        Assert.Equal(20, result.WhereParameters[1]);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithCallerOrderBy_AppendsPrimaryKeyTiebreaker()
    {
        // Paged caller-supplied OrderBy appends the primary key as a deterministic tie-breaker
        // so rows sharing a sort value cannot repeat or skip between pages.
        var query = new FeatureQuery
        {
            Limit = 10,
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("name"))
        };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("ORDER BY `name` ASC, `id` ASC", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsQuery_WithPaginationAndNoOrderBy_InjectsPrimaryKeyOrder()
    {
        // BuildObjectIdsQuery shares the OrderBy/Pagination append helpers, so the same
        // deterministic-order rule applies — paginated object-id reads must be reproducible
        // across calls.
        var query = new FeatureQuery { Limit = 5 };

        var result = _builder.BuildObjectIdsQuery(LayerId, query);

        Assert.Contains("ORDER BY `id` ASC LIMIT @p0", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_MariaDbFlavor_OmitsAxisOrderOptionOnSpatialFilter()
    {
        var mapping = new MySqlLayerMapping
        {
            LayerId = 12,
            TableName = "parcels",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = ["name"],
            GeometryType = GeometryType.Polygon
        };
        var builder = new MySqlFeatureQueryBuilder(
            new MySqlLayerMappingRegistry([mapping]),
            MySqlEngineFlavor.MariaDb);

        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [0x01],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326)
        };

        var result = builder.BuildSelectQuery(12, query);

        Assert.Contains("ST_GeomFromWKB(@p0, 4326)", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("axis-order", result.Sql, StringComparison.Ordinal);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithEnforcedSqlFilter_IncludesFilterInWhereClause()
    {
        // EnforcedSqlFilter uses @pN notation; MySQL builder re-numbers in sequence.
        var fragment = new SqlFragment("`status` = @p0", new object?[] { "active" });
        var query = new FeatureQuery { EnforcedSqlFilter = fragment };

        var result = _builder.BuildSelectQuery(LayerId, query);

        Assert.Contains("AND (`status` = @p0)", result.Sql, StringComparison.Ordinal);
        Assert.Contains("active", result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithEnforcedSqlFilterAndSqlFilter_EnforcedAppearsFirst()
    {
        var enforced = new SqlFragment("`tenant_id` = @p0", new object?[] { 42 });
        var caller = new SqlFragment("`status` = @p0", new object?[] { "active" });
        var query = new FeatureQuery { EnforcedSqlFilter = enforced, SqlFilter = caller };

        var result = _builder.BuildSelectQuery(LayerId, query);

        // Scope the ordering check to the WHERE clause so column names in SELECT don't skew positions.
        var whereStart = result.Sql.IndexOf("WHERE 1=1", StringComparison.Ordinal);
        Assert.True(whereStart >= 0, "SQL must contain WHERE 1=1");
        var whereClause = result.Sql[whereStart..];
        var enforcedPos = whereClause.IndexOf("tenant_id", StringComparison.Ordinal);
        var callerPos = whereClause.IndexOf("status", StringComparison.Ordinal);
        Assert.True(enforcedPos < callerPos, "EnforcedSqlFilter must precede SqlFilter in the generated SQL.");
        // The enforced parameter gets @p0, the caller's parameter gets @p1.
        Assert.Contains(42, result.WhereParameters.OfType<int>().Cast<object>());
        Assert.Contains("active", result.WhereParameters);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildSelectQuery_WithNonMySqlDialectFragment_ThrowsNotSupported()
    {
        var pgFragment = new SqlFragment("\"status\" = @p0", new object?[] { "active" })
        {
            Dialect = "postgresql"
        };

        Assert.Throws<NotSupportedException>(() =>
            _builder.BuildSelectQuery(LayerId, new FeatureQuery { SqlFilter = pgFragment }));
        Assert.Throws<NotSupportedException>(() =>
            _builder.BuildSelectQuery(LayerId, new FeatureQuery { EnforcedSqlFilter = pgFragment }));
    }

    [UnitTest]
    public void BuildSelectQuery_TextSearchUndeclaredField_ThrowsAndDeclaredFieldQuotesCanonicalCase()
    {
        var undeclaredQuery = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["secret_col"], [new FeatureSearchTerm[] { new("harbor", false) }])
        };

        Assert.Throws<ArgumentException>(() => _builder.BuildSelectQuery(LayerId, undeclaredQuery));

        var mixedCaseQuery = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["NAME"], [new FeatureSearchTerm[] { new("harbor", false) }])
        };

        var result = _builder.BuildSelectQuery(LayerId, mixedCaseQuery);
        Assert.Contains("`name`", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`NAME`", result.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelectQuery_PagedWithCallerOrderBy_AppendsPrimaryKeyTiebreaker()
    {
        var pagedQuery = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("name")],
            Limit = 10,
            Offset = 5
        };

        var paged = _builder.BuildSelectQuery(LayerId, pagedQuery);
        Assert.Contains("ORDER BY `name` ASC, `id` ASC LIMIT", paged.Sql, StringComparison.Ordinal);

        var withPk = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("name"), OrderByClause.Desc("ID")],
            Limit = 10
        };
        var withPkResult = _builder.BuildSelectQuery(LayerId, withPk);
        Assert.Contains("ORDER BY `name` ASC, `ID` DESC LIMIT", withPkResult.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`id` ASC", withPkResult.Sql, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Contains)]
    [InlineData(SpatialRelationship.Intersects)]
    public void BuildSelectQuery_BufferedNonDistanceRelationship_ThrowsNotSupported(SpatialRelationship relationship)
    {
        var filter = SpatialFilter.Create([0x01], relationship, srid: 4326) with { Distance = 1000 };
        Assert.Throws<NotSupportedException>(() => _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter }));
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Contains, "ST_Contains(ST_SRID(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), 0), ST_SRID(`geom`, 0))")]
    [InlineData(SpatialRelationship.Within, "ST_Within(ST_SRID(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), 0), ST_SRID(`geom`, 0))")]
    [InlineData(SpatialRelationship.Disjoint, "ST_Disjoint(ST_SRID(`geom`, 0), ST_SRID(ST_GeomFromWKB(@p0, 4326, 'axis-order=long-lat'), 0))")]
    public void BuildSelectQuery_GeographicEnvelopeExactRelations_ApplyPlanarStSridZero(SpatialRelationship relationship, string expected)
    {
        var filter = CreateEnvelopeFilter(BoundingBox.Create(-125, 25, -65, 50)) with { SpatialRelationship = relationship };
        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });
        Assert.Contains(expected, result.Sql, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Contains)]
    [InlineData(SpatialRelationship.Within)]
    [InlineData(SpatialRelationship.Crosses)]
    [InlineData(SpatialRelationship.Touches)]
    [InlineData(SpatialRelationship.Overlaps)]
    [InlineData(SpatialRelationship.Disjoint)]
    [InlineData(SpatialRelationship.Equals)]
    public void BuildSelectQuery_WideGeographicEnvelopeExactRelations_BindTheUndividedBox(SpatialRelationship relationship)
    {
        var filter = CreateEnvelopeFilter(BoundingBox.Create(-180, -90, 180, 90)) with { SpatialRelationship = relationship };

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });

        Assert.Equal(filter.Geometry, Assert.IsType<byte[]>(Assert.Single(result.WhereParameters)));
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Intersects)]
    [InlineData(SpatialRelationship.EnvelopeIntersects)]
    public void BuildSelectQuery_WideGeographicEnvelopeIndexRelations_BindTwoHalves(SpatialRelationship relationship)
    {
        var filter = CreateEnvelopeFilter(BoundingBox.Create(-180, -90, 180, 90)) with { SpatialRelationship = relationship };

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });

        var wkb = Assert.IsType<byte[]>(Assert.Single(result.WhereParameters));
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1)));
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Contains)]
    [InlineData(SpatialRelationship.Intersects)]
    public void BuildSelectQuery_AntimeridianCrossingBox_BindsBothHalvesUnchanged(SpatialRelationship relationship)
    {
        var halves = EnvelopeWkb.MultiPolygon(BoundingBox.Create(170, -20, 180, 20), BoundingBox.Create(-180, -20, -170, 20));
        var filter = SpatialFilter.Create(halves, relationship, srid: 4326) with { AntimeridianSplit = true };

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });

        Assert.Equal(halves, Assert.IsType<byte[]>(Assert.Single(result.WhereParameters)));
    }

    [UnitTest]
    public void BuildSelectQuery_IncludeNullGeometry_AppendsOrGeometryIsNull()
    {
        var filter = CreateEnvelopeFilter(BoundingBox.Create(-125, 25, -65, 50)) with { SpatialRelationship = SpatialRelationship.Contains };
        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter, IncludeNullGeometry = true });
        Assert.Contains("AND ((ST_Contains(", result.Sql, StringComparison.Ordinal);
        Assert.Contains(") OR `geom` IS NULL)", result.Sql, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData(MySqlEngineFlavor.MariaDb, 4326)]
    [InlineData(MySqlEngineFlavor.Mysql, 0)]
    public void BuildSelectQuery_SphereDistanceWithNonPointFilter_ThrowsNotSupported(MySqlEngineFlavor flavor, int srid)
    {
        var builder = new MySqlFeatureQueryBuilder(new MySqlLayerMappingRegistry([PointMapping(304, srid)]), flavor);
        var polygonWkb = new byte[5];
        polygonWkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(polygonWkb.AsSpan(1), 3u);
        var query = new FeatureQuery { SpatialFilter = SpatialFilter.CreateDistanceFilter(polygonWkb, distance: 100, srid: srid) };
        Assert.Throws<NotSupportedException>(() => builder.BuildSelectQuery(304, query));
    }
}
