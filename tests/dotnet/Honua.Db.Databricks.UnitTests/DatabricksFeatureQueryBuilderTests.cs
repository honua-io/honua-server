// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;
using Honua.TestKit.Attributes;

namespace Honua.Db.Databricks.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public class DatabricksFeatureQueryBuilderTests
{
    private static readonly byte[] PolygonWkb = [0x01, 0x03, 0x00, 0x00];

    private static SpatialFilter Envelope(SpatialRelationship relationship) => SpatialFilter.Create(
        geometry: [1, 2, 3, 4],
        spatialRelationship: relationship,
        srid: 4326,
        isSimpleEnvelope: true,
        allowEnvelopeOnly: true,
        envelopeMinX: -10,
        envelopeMinY: -5,
        envelopeMaxX: 10,
        envelopeMaxY: 5);

    private static DatabricksLayerMapping Mapping(params string[] attributes) => new()
    {
        LayerId = 1,
        Table = "parcels",
        Catalog = "main",
        Schema = "gis",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        GeometryType = GeometryType.Polygon,
        AttributeColumns = attributes.Length == 0 ? ["name", "owner"] : attributes,
    };

    private static SpatialFilter GeometryFilter(SpatialRelationship relationship, int? srid = 4326) => SpatialFilter.Create(
        geometry: PolygonWkb,
        spatialRelationship: relationship,
        srid: srid,
        isSimpleEnvelope: false);

    [Fact]
    public void BuildSelectQuery_TextSearch_BindsLiteralTermsInProviderDialect()
    {
        const string term = "Harbor%_'\\";
        var query = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["name", "owner"],
                [new FeatureSearchTerm[] { new(term, false), new("closed", true) }]),
            Limit = 2,
            Offset = 1
        };
        var result = DatabricksFeatureQueryBuilder.BuildSelect(Mapping("name", "owner"), query);
        Assert.Contains("INSTR(", result.Sql, StringComparison.Ordinal);
        Assert.Contains(" OR ", result.Sql, StringComparison.Ordinal);
        Assert.Contains("NOT ", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(term, result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ILIKE", result.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("attributes->>", result.Sql, StringComparison.Ordinal);
        Assert.Equal(term, result.Parameters[0].Value);
        Assert.Equal(term, result.Parameters[1].Value);
        Assert.Equal("closed", result.Parameters[2].Value);
        Assert.Equal("closed", result.Parameters[3].Value);
    }
    [Fact]
    public void BuildSelect_ProjectsIdGeometryHexAndAttributes_WithQualifiedTable()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery());

        Assert.Contains("`id` AS __honua_id", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("hex(st_asbinary(`geom`)) AS __honua_geom_hex", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("`name`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("`owner`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM `main`.`gis`.`parcels`", statement.Sql, StringComparison.Ordinal);
        Assert.Empty(statement.Parameters);
    }

    [Fact]
    public void BuildSelect_TranslatesWhereClause_ToParameterizedSparkSql()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { Where = "owner = 'acme'" });

        // The literal is parameterized (no inline 'acme'); the column is backtick-quoted.
        Assert.Contains("WHERE (`owner` = :f0)", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("'acme'", statement.Sql, StringComparison.Ordinal);
        Assert.Single(statement.Parameters);
        Assert.Equal("f0", statement.Parameters[0].Name);
        Assert.Equal("acme", statement.Parameters[0].Value);
    }

    [Fact]
    public void BuildSelect_TranslatesNumericComparison_WithTypedParameter()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping("name", "owner", "pop"), new FeatureQuery { Where = "pop >= 1000" });

        Assert.Contains("`pop` >= :f0", statement.Sql, StringComparison.Ordinal);
        Assert.Equal("1000", statement.Parameters[0].Value);
        Assert.Equal("BIGINT", statement.Parameters[0].Type);
    }

    [Fact]
    public void BuildSelect_TranslatesInList_Parameterized()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping("name", "owner", "code"), new FeatureQuery { Where = "code IN (1, 2, 3)" });

        Assert.Contains("`code` IN (:f0, :f1, :f2)", statement.Sql, StringComparison.Ordinal);
        Assert.Equal(3, statement.Parameters.Count);
    }

    [Fact]
    public void BuildSelect_TranslatesIsNull()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { Where = "owner IS NULL" });

        Assert.Contains("`owner` IS NULL", statement.Sql, StringComparison.Ordinal);
        Assert.Empty(statement.Parameters);
    }

    [Fact]
    public void BuildSelect_WhereWithUnknownField_Throws()
    {
        // Unknown fields are a client validation error (ArgumentException -> HTTP 400),
        // distinct from capability rejections (NotSupportedException).
        Assert.Throws<UnknownFilterFieldException>(
            () => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { Where = "not_a_column = 1" }));
    }

    [Fact]
    public void BuildSelect_ElevenWhereParametersAfterSearchParameters_EachMarkerBindsItsOwnValue()
    {
        var query = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["name"], [new FeatureSearchTerm[] { new("harbor", false) }]),
            Where = "code IN (100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110)",
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping("name", "owner", "code"), query);

        var markers = System.Text.RegularExpressions.Regex.Matches(statement.Sql, @":(f\d+)")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        var bound = statement.Parameters.Where(p => p.Name.StartsWith('f')).ToList();
        Assert.Equal(11, bound.Count);
        Assert.Equal(bound.Select(p => p.Name).ToHashSet(StringComparer.Ordinal), markers);
        var first = statement.Parameters.Count - bound.Count;
        for (var i = 0; i < bound.Count; i++)
        {
            Assert.Equal($"f{first + i}", bound[i].Name);
            Assert.Equal((100 + i).ToString(CultureInfo.InvariantCulture), bound[i].Value);
        }
    }

    [Fact]
    public void BuildSelect_WhereParametersAndObjectIds_DoNotCollide()
    {
        var query = new FeatureQuery { Where = "owner = 'acme'", ObjectIds = [7L] };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains(":f0", statement.Sql, StringComparison.Ordinal);
        Assert.Contains(":oid0", statement.Sql, StringComparison.Ordinal);
        Assert.Equal(2, statement.Parameters.Count);
    }

    [Fact]
    public void BuildSelect_WithObjectIds_BindsNamedParameters()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { ObjectIds = [10L, 20L] });

        Assert.Contains("`id` IN (:oid0, :oid1)", statement.Sql, StringComparison.Ordinal);
        Assert.Equal(2, statement.Parameters.Count);
        Assert.Equal("oid0", statement.Parameters[0].Name);
        Assert.Equal("10", statement.Parameters[0].Value);
        Assert.Equal("BIGINT", statement.Parameters[0].Type);
        Assert.Equal("20", statement.Parameters[1].Value);
    }

    [Fact]
    public void BuildSelect_PagedWithoutOrderBy_OrdersByPrimaryKey()
    {
        var query = new FeatureQuery { Limit = 50, Offset = 100 };

        var select = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);
        var objectIds = DatabricksFeatureQueryBuilder.BuildObjectIds(Mapping(), query);

        Assert.Contains("ORDER BY `id` LIMIT 50", select.Sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY `id` LIMIT 50", objectIds.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_AppliesLimitOffsetAndOrderBy()
    {
        var query = new FeatureQuery
        {
            Limit = 50,
            Offset = 100,
            OrderBy = [OrderByClause.Asc("name"), OrderByClause.Desc("owner")],
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains("ORDER BY `name` ASC, `owner` DESC", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT 50", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("OFFSET 100", statement.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("eo:cloud_cover")]
    [InlineData("owner.name")]
    [InlineData("cloud-cover")]
    public void BuildSelect_WithExtendedOrderByField_QuotesSingleIdentifier(string field)
    {
        var query = new FeatureQuery { OrderBy = [OrderByClause.Asc(field)] };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(field), query);

        Assert.Contains($"ORDER BY `{field}` ASC", statement.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("name;DROP")]
    [InlineData("owner name")]
    [InlineData("name/name")]
    public void BuildSelect_WithUnsafeOrderByField_Throws(string field)
    {
        var query = new FeatureQuery { OrderBy = [OrderByClause.Asc(field)] };

        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(field), query));
    }

    [Fact]
    public void BuildSelect_WithOutFields_ProjectsOnlyRequestedConfiguredColumns()
    {
        var query = new FeatureQuery { OutFields = ["name"] };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains("`name`", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(", `owner`", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_ExcludeAttributes_ProjectsNoAttributeColumns()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { ExcludeAttributes = true });

        Assert.DoesNotContain("`name`", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`owner`", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_EmptyOutFields_ProjectsNoAttributeColumns()
    {
        var defaults = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery());
        Assert.Contains("`name`", defaults.Sql, StringComparison.Ordinal);
        Assert.Contains("`owner`", defaults.Sql, StringComparison.Ordinal);

        var unset = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { OutFields = default(ImmutableArray<string>) });
        Assert.Contains("`name`", unset.Sql, StringComparison.Ordinal);
        Assert.Contains("`owner`", unset.Sql, StringComparison.Ordinal);

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { OutFields = ImmutableArray<string>.Empty });

        Assert.DoesNotContain("`name`", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`owner`", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildCount_EmitsCountStarWithFilter()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildCount(Mapping("name", "owner", "x"), new FeatureQuery { Where = "x > 1" });

        Assert.StartsWith("SELECT COUNT(*) AS __honua_count FROM `main`.`gis`.`parcels`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("WHERE (`x` > :f0)", statement.Sql, StringComparison.Ordinal);
        Assert.Single(statement.Parameters);
    }

    [Fact]
    public void BuildExtent_EmitsStMinMaxAggregates()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildExtent(Mapping(), null);

        Assert.Contains("MIN(st_xmin(`geom`))", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("MAX(st_ymax(`geom`))", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildObjectIds_SelectsPrimaryKeyOnly()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildObjectIds(Mapping(), new FeatureQuery());

        Assert.StartsWith("SELECT `id` AS __honua_id FROM", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("st_asbinary", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_EnvelopeSpatialFilter_EmitsStIntersects()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { SpatialFilter = Envelope(SpatialRelationship.Intersects) });

        Assert.Contains("st_intersects(`geom`, st_geomfromtext('POLYGON((", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("))', 4326))", statement.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SpatialRelationship.Contains, "st_contains(st_geomfromtext('POLYGON((")]
    [InlineData(SpatialRelationship.Within, "st_within(st_geomfromtext('POLYGON((")]
    [InlineData(SpatialRelationship.Disjoint, "st_disjoint(`geom`, st_geomfromtext('POLYGON((")]
    [InlineData(SpatialRelationship.Crosses, "st_crosses(`geom`, st_geomfromtext('POLYGON((")]
    [InlineData(SpatialRelationship.Touches, "st_touches(`geom`, st_geomfromtext('POLYGON((")]
    [InlineData(SpatialRelationship.Overlaps, "st_overlaps(`geom`, st_geomfromtext('POLYGON((")]
    [InlineData(SpatialRelationship.Equals, "st_equals(`geom`, st_geomfromtext('POLYGON((")]
    public void BuildSelect_EnvelopeSpatialFilter_UsesMappedRelationship(SpatialRelationship relationship, string expected)
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { SpatialFilter = Envelope(relationship) });

        Assert.Contains(expected, statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("st_intersects(", statement.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SpatialRelationship.EnvelopeIntersects)]
    [InlineData(SpatialRelationship.WithinDistance)]
    [InlineData(SpatialRelationship.BeyondDistance)]
    [InlineData(SpatialRelationship.NearestNeighbor)]
    public void BuildSelect_UnsupportedEnvelopeRelationship_Throws(SpatialRelationship relationship)
    {
        var withCoordinates = new FeatureQuery { SpatialFilter = Envelope(relationship) };
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), withCoordinates));
    }

    [Fact]
    public void BuildSelect_FeatureServerObjectIdFilter_FiltersByPrimaryKey()
    {
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("NULLIF(\"attributes\" ->> 'id', '')::bigint IN (@p0, @p1)", new object?[] { 10L, 20L }),
            SqlFilterSupplementsWhere = true
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains("`id` IN (:oid0, :oid1)", statement.Sql, StringComparison.Ordinal);
        Assert.Equal(new string?[] { "10", "20" }, statement.Parameters.Select(parameter => parameter.Value));
    }

    [Fact]
    public void BuildSelect_SupplementalSqlFilter_DoesNotEmitWhereThatIgnoresIt()
    {
        var query = new FeatureQuery
        {
            Where = "owner = 'acme'",
            SqlFilter = new SqlFragment("(attributes->>'owner') = @p0 AND observed_at > @p1", new object?[] { "acme", 1 }),
            SqlFilterSupplementsWhere = true
        };

        var ex = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query));
        Assert.Contains("supplemental", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSelect_WhereWithTranslatedSqlFilter_StillUsesWhere()
    {
        var query = new FeatureQuery
        {
            Where = "owner = 'acme'",
            SqlFilter = new SqlFragment("(attributes->>'owner') = @p0", new object?[] { "acme" })
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains("WHERE (`owner` = :f0)", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_PrimaryProviderSqlFilterWithSourceExpression_RetranslatesForDatabricks()
    {
        var expression = new BinaryExpression(
            new PropertyReference("owner"), BinaryOperator.Equal, new Literal("acme", LiteralType.Text));
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("(attributes->>'owner') = @p0", new object?[] { "acme" })
            {
                SourceExpression = expression,
            },
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains("WHERE (`owner` = :f0)", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("->>", statement.Sql, StringComparison.Ordinal);
        Assert.Contains(statement.Parameters, parameter => parameter.Name == "f0" && parameter.Value == "acme");
    }

    [Fact]
    public void BuildSelect_PrimaryProviderSqlFilterWithoutSourceExpression_Throws()
    {
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("(attributes->>'owner') = @p0", new object?[] { "acme" }),
        };

        var ex = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query));
        Assert.Contains("provider-neutral filter expression", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SpatialRelationship.Intersects, "st_intersects(`geom`, st_geomfromwkb(unhex(:geom0), 4326))")]
    [InlineData(SpatialRelationship.Contains, "st_contains(st_geomfromwkb(unhex(:geom0), 4326), `geom`)")]
    [InlineData(SpatialRelationship.Within, "st_within(st_geomfromwkb(unhex(:geom0), 4326), `geom`)")]
    [InlineData(SpatialRelationship.Disjoint, "st_disjoint(`geom`, st_geomfromwkb(unhex(:geom0), 4326))")]
    [InlineData(SpatialRelationship.EnvelopeIntersects, "st_intersects(st_envelope(`geom`), st_envelope(st_geomfromwkb(unhex(:geom0), 4326)))")]
    public void BuildSelect_NonEnvelopeSpatialFilter_EmitsBoundPredicate(SpatialRelationship relationship, string expected)
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { SpatialFilter = GeometryFilter(relationship) });

        Assert.Contains(expected, statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("01030000", statement.Sql, StringComparison.OrdinalIgnoreCase);
        var parameter = Assert.Single(statement.Parameters);
        Assert.Equal("geom0", parameter.Name);
        Assert.Equal("01030000", parameter.Value);
        Assert.Equal("STRING", parameter.Type);
    }

    [Fact]
    public void BuildSelect_NonEnvelopeSpatialFilter_UnspecifiedSrid_UsesLayerSrid()
    {
        AssertUsesLayerSrid(null);
        AssertUsesLayerSrid(0);

        static void AssertUsesLayerSrid(int? srid)
        {
            var statement = DatabricksFeatureQueryBuilder.BuildSelect(
                Mapping(),
                new FeatureQuery { SpatialFilter = GeometryFilter(SpatialRelationship.Intersects, srid) });

            Assert.Contains("st_geomfromwkb(unhex(:geom0), 4326)", statement.Sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BuildSelect_NonEnvelopeSpatialFilter_MatchingSrid_UsesThatSrid()
    {
        var mapping = new DatabricksLayerMapping
        {
            LayerId = 1,
            Table = "parcels",
            Catalog = "main",
            Schema = "gis",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 3857,
            GeometryType = GeometryType.Polygon,
            AttributeColumns = ["name", "owner"],
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(
            mapping,
            new FeatureQuery { SpatialFilter = GeometryFilter(SpatialRelationship.Within, 3857) });

        Assert.Contains("st_within(st_geomfromwkb(unhex(:geom0), 3857), `geom`)", statement.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    public void BuildSelect_EwkbWithEmbeddedSrid_BindsIsoWkbWithoutEmbeddedSrid(uint geometryType)
    {
        var ewkb = EwkbWithEmbeddedSrid(geometryType, srid: 4326);
        var ewkbType = BinaryPrimitives.ReadUInt32LittleEndian(ewkb.AsSpan(1));
        Assert.NotEqual(0u, ewkbType & 0x20000000u);

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(
            Mapping(),
            new FeatureQuery
            {
                SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: 4326),
            });

        var parameter = Assert.Single(statement.Parameters);
        var bound = Convert.FromHexString(parameter.Value!);
        var boundType = BinaryPrimitives.ReadUInt32LittleEndian(bound.AsSpan(1));
        Assert.Equal(0u, boundType & 0x20000000u);
        Assert.Equal(geometryType, boundType);
        Assert.Equal(Convert.ToHexString(WkbSridNormalizer.RemoveEmbeddedSrid(ewkb)), parameter.Value);
        Assert.Contains("st_geomfromwkb(unhex(:geom0), 4326)", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_EwkbWithEmbeddedSrid_CrossSrid_StillThrows()
    {
        var ewkb = EwkbWithEmbeddedSrid(geometryType: 3, srid: 4326);

        var ex = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(
            Mapping(),
            new FeatureQuery
            {
                SpatialFilter = SpatialFilter.Create(ewkb, SpatialRelationship.Intersects, srid: 3857),
            }));

        Assert.Contains("Cross-SRID", ex.Message, StringComparison.Ordinal);
    }

    private static byte[] EwkbWithEmbeddedSrid(uint geometryType, int srid)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(1);
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(word, geometryType | 0x2000_0000);
        stream.Write(word);
        BinaryPrimitives.WriteInt32LittleEndian(word, srid);
        stream.Write(word);
        if (geometryType == 1)
        {
            stream.Write(new byte[16]);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, 0);
            stream.Write(word);
        }

        return stream.ToArray();
    }

    [Fact]
    public void BuildSelect_NonEnvelopeSpatialFilter_CrossSrid_Throws()
    {
        var ex = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(
            Mapping(),
            new FeatureQuery { SpatialFilter = GeometryFilter(SpatialRelationship.Intersects, 3857) }));

        Assert.Contains("Cross-SRID", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_EnvelopeSpatialFilter_CrossSrid_Throws()
    {
        var crossSridEnvelope = SpatialFilter.Create(
            geometry: [1, 2, 3, 4],
            spatialRelationship: SpatialRelationship.Intersects,
            srid: 3857,
            isSimpleEnvelope: true,
            allowEnvelopeOnly: true,
            envelopeMinX: -10,
            envelopeMinY: -5,
            envelopeMaxX: 10,
            envelopeMaxY: 5);

        var ex = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(
            Mapping(),
            new FeatureQuery { SpatialFilter = crossSridEnvelope }));

        Assert.Contains("Cross-SRID", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildCount_DifferentOutputSrid_PreservesFilteredQuery()
    {
        var mapping = Mapping();
        var query = new FeatureQuery
        {
            OutputSrid = 3857,
            ObjectIds = [7L, 9L],
        };

        var expected = DatabricksFeatureQueryBuilder.BuildCount(mapping, query with { OutputSrid = null });
        var actual = DatabricksFeatureQueryBuilder.BuildCount(mapping, query);

        Assert.Equal(expected.Sql, actual.Sql);
        Assert.NotEmpty(actual.Parameters);
        Assert.Equal(expected.Parameters, actual.Parameters);
    }

    [Fact]
    public void BuildObjectIds_DifferentOutputSrid_PreservesFilteredQuery()
    {
        var mapping = Mapping();
        var query = new FeatureQuery
        {
            OutputSrid = 3857,
            ObjectIds = [7L, 9L],
        };

        var expected = DatabricksFeatureQueryBuilder.BuildObjectIds(mapping, query with { OutputSrid = null });
        var actual = DatabricksFeatureQueryBuilder.BuildObjectIds(mapping, query);

        Assert.Equal(expected.Sql, actual.Sql);
        Assert.NotEmpty(actual.Parameters);
        Assert.Equal(expected.Parameters, actual.Parameters);
    }

    [Fact]
    public void BuildStatistics_DifferentOutputSrid_PreservesFilteredQuery()
    {
        var mapping = Mapping();
        var query = new FeatureQuery
        {
            OutputSrid = 3857,
            ObjectIds = [7L, 9L],
            OutStatistics = [new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "owner", OutStatisticFieldName = "total" }],
        };

        var expected = DatabricksFeatureQueryBuilder.BuildStatistics(mapping, query with { OutputSrid = null });
        var actual = DatabricksFeatureQueryBuilder.BuildStatistics(mapping, query);

        Assert.Equal(expected.Sql, actual.Sql);
        Assert.NotEmpty(actual.Parameters);
        Assert.Equal(expected.Parameters, actual.Parameters);
    }

    [Fact]
    public void BuildGeometryQueries_OutputSridDifferentFromLayer_ThrowsNotSupported()
    {
        var mapping = Mapping();
        var query = new FeatureQuery { OutputSrid = 3857 };

        var ex = Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(mapping, query));
        Assert.Contains("Output SRID", ex.Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildExtent(mapping, query));
    }

    [Fact]
    public void BuildSelect_OutputSridMatchingLayer_Succeeds()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), new FeatureQuery { OutputSrid = 4326 });

        Assert.Contains("hex(st_asbinary(`geom`))", statement.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SpatialRelationship.WithinDistance)]
    [InlineData(SpatialRelationship.BeyondDistance)]
    [InlineData(SpatialRelationship.NearestNeighbor)]
    [InlineData(SpatialRelationship.Crosses)]
    [InlineData(SpatialRelationship.Touches)]
    [InlineData(SpatialRelationship.Overlaps)]
    [InlineData(SpatialRelationship.Equals)]
    public void BuildSelect_UnsupportedNonEnvelopeRelationship_Throws(SpatialRelationship relationship)
    {
        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(
            Mapping(),
            new FeatureQuery { SpatialFilter = GeometryFilter(relationship) }));
    }

    [Fact]
    public void BuildCount_NonEnvelopeSpatialFilter_BindsGeometryBesideWhere()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildCount(
            Mapping(),
            new FeatureQuery
            {
                Where = "owner = 'acme'",
                SpatialFilter = GeometryFilter(SpatialRelationship.Disjoint),
            });

        Assert.Contains("(`owner` = :f0)", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("st_disjoint(`geom`, st_geomfromwkb(unhex(:geom1), 4326))", statement.Sql, StringComparison.Ordinal);
        Assert.Equal("acme", statement.Parameters[0].Value);
        Assert.Equal("01030000", statement.Parameters[1].Value);
        Assert.Equal("geom1", statement.Parameters[1].Name);
    }

    [Fact]
    public void BuildSelect_TemporalFilter_Throws()
    {
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter { PropertyName = "ts", PropertyType = TemporalPropertyType.DateTime },
        };

        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query));
    }

    [Fact]
    public void BuildStatistics_EmitsAggregateColumns()
    {
        var query = new FeatureQuery
        {
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "owner", OutStatisticFieldName = "owner_count" },
                new StatisticDefinition { StatisticType = StatisticType.Sum, OnStatisticField = "pop", OutStatisticFieldName = "pop_sum" },
            ],
        };

        var statement = DatabricksFeatureQueryBuilder.BuildStatistics(Mapping("name", "owner", "pop"), query);

        Assert.Contains("COUNT(`owner`) AS `owner_count`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("SUM(`pop`) AS `pop_sum`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("FROM `main`.`gis`.`parcels`", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("GROUP BY", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_WithGroupBy_EmitsGroupByAndProjectsGroupColumns()
    {
        var query = new FeatureQuery
        {
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Avg, OnStatisticField = "pop", OutStatisticFieldName = "pop_avg" },
            ],
            GroupByFields = ["owner"],
        };

        var statement = DatabricksFeatureQueryBuilder.BuildStatistics(Mapping("name", "owner", "pop"), query);

        Assert.Contains("SELECT `owner`, AVG(`pop`) AS `pop_avg`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("GROUP BY `owner`", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_StddevAndVar_UseSparkSampleFunctions()
    {
        var query = new FeatureQuery
        {
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Stddev, OnStatisticField = "pop", OutStatisticFieldName = "pop_sd" },
                new StatisticDefinition { StatisticType = StatisticType.Var, OnStatisticField = "pop", OutStatisticFieldName = "pop_var" },
            ],
        };

        var statement = DatabricksFeatureQueryBuilder.BuildStatistics(Mapping("name", "owner", "pop"), query);

        Assert.Contains("STDDEV_SAMP(`pop`) AS `pop_sd`", statement.Sql, StringComparison.Ordinal);
        Assert.Contains("VAR_SAMP(`pop`) AS `pop_var`", statement.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_FiltersByWhereClause()
    {
        var query = new FeatureQuery
        {
            Where = "owner = 'acme'",
            OutStatistics =
            [
                new StatisticDefinition { StatisticType = StatisticType.Count, OnStatisticField = "owner", OutStatisticFieldName = "n" },
            ],
        };

        var statement = DatabricksFeatureQueryBuilder.BuildStatistics(Mapping(), query);

        Assert.Contains("WHERE (`owner` = :f0)", statement.Sql, StringComparison.Ordinal);
        Assert.Equal("acme", statement.Parameters[0].Value);
    }

    [Fact]
    public void BuildStatistics_NoStatistics_ReturnsEmptyResultQuery()
    {
        var statement = DatabricksFeatureQueryBuilder.BuildStatistics(Mapping(), new FeatureQuery());

        Assert.Equal("SELECT 1 WHERE FALSE", statement.Sql);
        Assert.Empty(statement.Parameters);
    }

    [UnitTest]
    public void BuildSelect_TextSearchUndeclaredField_ThrowsAndDeclaredFieldQuotesCanonicalCase()
    {
        var mapping = Mapping("Name", "Owner");
        var undeclaredQuery = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["secret_col"], [new FeatureSearchTerm[] { new("harbor", false) }])
        };

        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildSelect(mapping, undeclaredQuery));

        var mixedCaseQuery = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["name"], [new FeatureSearchTerm[] { new("harbor", false) }])
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(mapping, mixedCaseQuery);
        Assert.Contains("`Name`", statement.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`name`", statement.Sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSelect_PagedWithCallerOrderBy_AppendsPrimaryKeyTiebreaker()
    {
        var mapping = Mapping("name", "owner");
        var pagedQuery = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("name")],
            Limit = 10,
            Offset = 5
        };

        var paged = DatabricksFeatureQueryBuilder.BuildSelect(mapping, pagedQuery);
        Assert.Contains("ORDER BY `name` ASC, `id` ASC LIMIT", paged.Sql, StringComparison.Ordinal);

        var withPk = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("name"), OrderByClause.Desc("ID")],
            Limit = 10
        };
        var withPkResult = DatabricksFeatureQueryBuilder.BuildSelect(mapping, withPk);
        Assert.Contains("ORDER BY `name` ASC, `id` DESC LIMIT", withPkResult.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildStatistics_AndH3_ExtendedAttributeNames_AreAccepted()
    {
        var mapping = Mapping("eo:cloud_cover", "owner.name");
        var stat = new StatisticDefinition { StatisticType = StatisticType.Avg, OnStatisticField = "eo:cloud_cover", OutStatisticFieldName = "avg_cloud" };
        var statsSql = DatabricksFeatureQueryBuilder.BuildStatistics(mapping, new FeatureQuery { GroupByFields = ["owner.name"], OutStatistics = [stat] }).Sql;
        var h3Sql = DatabricksFeatureQueryBuilder.BuildH3Aggregation(mapping, new FeatureQuery(), new H3AggregationQuery { Resolution = 6, OutStatistics = [stat] }).Sql;

        Assert.Contains("GROUP BY `owner.name`", statsSql, StringComparison.Ordinal);
        Assert.Contains("AVG(`eo:cloud_cover`) AS `avg_cloud`", statsSql, StringComparison.Ordinal);
        Assert.Contains("AVG(`eo:cloud_cover`) AS `avg_cloud`", h3Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSelect_FractionalTimestampAndTimeLiterals_PreserveFractionalSeconds()
    {
        var mapping = Mapping("ts", "observed_time");
        var tsStatement = DatabricksFeatureQueryBuilder.BuildSelect(mapping, new FeatureQuery { Where = "ts = TIMESTAMP '2024-01-01 12:00:00.500'" });
        var timeLiteral = new TimeOnly(12, 34, 56, 500);
        var timeFilter = new SqlFragment("observed_time = $1", [timeLiteral])
        {
            SourceExpression = new BinaryExpression(BinaryOperator.Equal, new PropertyReference("observed_time"), new Literal(timeLiteral, LiteralType.DateTime)),
        };
        var timeStatement = DatabricksFeatureQueryBuilder.BuildSelect(mapping, new FeatureQuery { SqlFilter = timeFilter });

        Assert.Equal("2024-01-01 12:00:00.5", Assert.Single(tsStatement.Parameters).Value);
        Assert.Equal("12:34:56.5", Assert.Single(timeStatement.Parameters).Value);
        Assert.Equal("2024-01-01 12:00:00.25", DatabricksFeatureQueryBuilder.RenderParameter(new DateTime(2024, 1, 1, 12, 0, 0, 250, DateTimeKind.Utc)).Value);
        Assert.Equal("2024-01-01 12:00:00", DatabricksFeatureQueryBuilder.RenderParameter(new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc)).Value);
    }
}
