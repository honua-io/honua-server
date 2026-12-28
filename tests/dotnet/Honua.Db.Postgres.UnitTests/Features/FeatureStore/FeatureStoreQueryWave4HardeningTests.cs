// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureStoreQueryWave4HardeningTests
{
    private static readonly byte[] SampleGeometry = [1, 2, 3];

    private static FeatureQueryBuilder CreateQueryBuilder()
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(pool, new GeometryProcessor(geoJsonTextPrecision: 8));
    }

    private static FeatureDataAccess CreateDataAccess()
    {
        var dictionaryPool = new DefaultObjectPoolProvider()
            .Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>());
        var deps = new FeatureDataAccessDependencies(
            Substitute.For<IAdoNetDatabaseConnectionProvider>(),
            new GeometryProcessor(),
            Substitute.For<IFeatureCacheManager>(),
            dictionaryPool,
            StatementCache: null,
            NullLogger<FeatureDataAccess>.Instance,
            PerformanceOptions: null,
            LimitsOptions: null,
            PerformanceMonitor: null,
            SchemaName: "honua");
        return new FeatureDataAccess(deps);
    }

    private static MetadataV2Object CreatePointResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-w4", Name = "Points" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape",
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
            ],
        };

    private static NpgsqlCommand BindQueryParameters(CoreParameterizedQuery query, FeatureQuery featureQuery, int layerId)
    {
        var method = typeof(FeatureDataAccess).GetMethod("AddQueryParameters", BindingFlags.NonPublic | BindingFlags.Static)!;
        var command = new NpgsqlCommand(query.Sql);
        method.Invoke(null, [command, featureQuery, layerId, query.WhereParameters]);
        return command;
    }

    private static int MaxPlaceholderIndex(string sql)
        => Regex.Matches(sql, @"\$(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0)
            .Max();

    [Fact]
    public void AddQueryParameters_ObjectIdsWithKnnAndReturnDistance_DoesNotShiftParameters()
    {
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            PublicIdAttributeName = "source_id",
            ReturnPublicObjectIds = true,
            SqlFilter = new SqlFragment("attributes->>'name' = @p0", ["alpha"]),
            SpatialFilter = SpatialFilter.CreateKnnFilter(SampleGeometry, count: 5, returnDistance: true, srid: 4326)
        };
        var built = CreateQueryBuilder().BuildObjectIdsQuery(7, query);
        using var command = BindQueryParameters(built, query, layerId: 7);

        command.Parameters.Count.Should().Be(MaxPlaceholderIndex(built.Sql));
        command.Parameters[0].Value.Should().Be(7);
        command.Parameters[1].Value.Should().Be("source_id");
        command.Parameters[2].Value.Should().Be("alpha");
        command.Parameters[3].Value.Should().BeSameAs(SampleGeometry);
        command.Parameters[4].Value.Should().Be(5);
    }

    [Fact]
    public void AddQueryParameters_CountWithKnnAndReturnDistance_BindsOnlyLayerAndWhereParameters()
    {
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            Limit = 10,
            Offset = 2,
            SqlFilter = new SqlFragment("attributes->>'name' = @p0", ["beta"]),
            SpatialFilter = SpatialFilter.CreateKnnFilter(SampleGeometry, count: 5, returnDistance: true, srid: 4326)
        };
        var built = CreateQueryBuilder().BuildCountQuery(3, query);
        using var command = BindQueryParameters(built, query, layerId: 3);

        command.Parameters.Count.Should().Be(MaxPlaceholderIndex(built.Sql));
        command.Parameters.Select(p => p.Value).Should().Equal(3, "beta");
    }

    [Fact]
    public void AddQueryParameters_GeobufWithKnnAndReturnDistance_DoesNotPrependDistanceGeometry()
    {
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.CreateKnnFilter(SampleGeometry, count: 4, returnDistance: true, srid: 4326)
        };
        var built = CreateQueryBuilder().BuildSelectGeobufQuery(CreatePointResource(), 9, query);
        using var command = BindQueryParameters(built, query, layerId: 9);

        command.Parameters.Count.Should().Be(MaxPlaceholderIndex(built.Sql));
        command.Parameters[0].Value.Should().Be(9);
        command.Parameters[1].Value.Should().Be("name");
        command.Parameters[2].Value.Should().BeSameAs(SampleGeometry);
        command.Parameters[3].Value.Should().Be(4);
    }

    [Fact]
    public void AddQueryParameters_ProjectedPointWithKnnAndReturnDistance_BindsPaginationOnly()
    {
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            Limit = 7,
            Offset = 3,
            SpatialFilter = SpatialFilter.CreateKnnFilter(SampleGeometry, count: 4, returnDistance: true, srid: 4326)
        };
        var built = CreateQueryBuilder().BuildProjectedPointQuery(2, query);
        using var command = BindQueryParameters(built, query, layerId: 2);

        command.Parameters.Count.Should().Be(MaxPlaceholderIndex(built.Sql));
        command.Parameters.Select(p => p.Value).Should().Equal(2, 7, 3);
    }

    [Fact]
    public void AddQueryParameters_SelectDistinctWithKnn_BindsRegularLimitWithoutGeometry()
    {
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            Distinct = true,
            Limit = 6,
            SpatialFilter = SpatialFilter.CreateKnnFilter(SampleGeometry, count: 4, returnDistance: false, srid: 4326)
        };
        var built = CreateQueryBuilder().BuildSelectQuery(5, query);
        using var command = BindQueryParameters(built, query, layerId: 5);

        command.Parameters.Count.Should().Be(MaxPlaceholderIndex(built.Sql));
        command.Parameters.Select(p => p.Value).Should().Equal(5, 6);
    }

    [Fact]
    public void BuildRawAndObjectIdsQueries_WhenPublicIdIsMasked_SuppressesPromotion()
    {
        var qb = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            PublicIdAttributeName = "secret_id",
            ReturnPublicObjectIds = true,
            EnforcedMaskedFields = ["SECRET_ID"]
        };

        var rawGeoJson = qb.BuildSelectRawGeoJsonQuery(1, query);
        var rawPoint = qb.BuildSelectGeoServicesPointQuery(1, query);
        var objectIds = qb.BuildObjectIdsQuery(1, query);

        rawGeoJson.Sql.Should().Contain("NULL AS public_id");
        rawGeoJson.Sql.Should().NotContain("attributes -> $");
        rawPoint.Sql.Should().Contain("NULL AS public_id");
        rawPoint.Sql.Should().NotContain("attributes -> $");
        objectIds.Sql.Should().StartWith("SELECT objectid FROM ");
        objectIds.Sql.Should().NotContain("COALESCE((attributes ->>");
    }

    [Theory]
    [InlineData("default")]
    [InlineData("gml")]
    [InlineData("geojson")]
    [InlineData("raw-geojson")]
    [InlineData("kml")]
    public void BuildFormatQueries_WithDistinct_EmitsDistinctAndSuppressesIdentity(string format)
    {
        var qb = CreateQueryBuilder();
        var query = new FeatureQuery { Distinct = true, Limit = 10 };
        var built = format switch
        {
            "default" => qb.BuildSelectQuery(1, query),
            "gml" => qb.BuildSelectGmlQuery(1, query),
            "geojson" => qb.BuildSelectGeoJsonQuery(1, query),
            "raw-geojson" => qb.BuildSelectRawGeoJsonQuery(1, query),
            "kml" => qb.BuildSelectKmlQuery(1, query),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };

        built.Sql.Should().Contain("SELECT DISTINCT 0::bigint AS objectid, NULL AS geometry");
        built.Sql.Should().NotContain("ST_AsBinary(").And.NotContain("ST_AsGML(").And.NotContain("ST_AsGeoJSON(").And.NotContain("ST_AsKML(");
        if (format == "raw-geojson")
        {
            built.Sql.Should().StartWith("SELECT objectid, geometry, public_id, attributes FROM (");
            built.Sql.Should().Contain("NULL AS public_id");
        }
    }

    [Theory]
    [InlineData("default")]
    [InlineData("gml")]
    [InlineData("geojson")]
    [InlineData("raw-geojson")]
    [InlineData("kml")]
    public void BuildFormatQueries_WithDistinctAndReturnDistance_ThrowsNotSupported(string format)
    {
        var qb = CreateQueryBuilder();
        var query = new FeatureQuery
        {
            Distinct = true,
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.CreateKnnFilter(SampleGeometry, count: 3, returnDistance: true, srid: 4326)
        };

        Action act = format switch
        {
            "default" => () => qb.BuildSelectQuery(1, query),
            "gml" => () => qb.BuildSelectGmlQuery(1, query),
            "geojson" => () => qb.BuildSelectGeoJsonQuery(1, query),
            "raw-geojson" => () => qb.BuildSelectRawGeoJsonQuery(1, query),
            "kml" => () => qb.BuildSelectKmlQuery(1, query),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };

        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void FilterFeatureFields_SupportsWildcardAndCaseInsensitiveKeys()
    {
        var method = typeof(FeatureDataAccess).GetMethod("FilterFeatureFields", BindingFlags.NonPublic | BindingFlags.Static)!;
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Oak").Add("height", 12));

        var wildcard = (Feature)method.Invoke(null, [feature, ImmutableArray.Create("*")])!;
        var matched = (Feature)method.Invoke(null, [feature, ImmutableArray.Create("NAME")])!;
        var missing = (Feature)method.Invoke(null, [feature, ImmutableArray.Create("other")])!;

        wildcard.Attributes.Keys.Should().BeEquivalentTo(["name", "height"]);
        matched.Attributes.Should().ContainSingle().Which.Key.Should().Be("name");
        missing.Attributes.Should().BeEmpty();
    }

    [Fact]
    public void ResolveVersionedIsolationLevel_HandlesExpectedMaxGenerationAndOrderedSingleUpdate()
    {
        var method = typeof(FeatureDataAccess).GetMethod("ResolveVersionedIsolationLevel", BindingFlags.NonPublic | BindingFlags.Static)!;
        var feature = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty);

        var maxGenBatch = new FeatureEditBatch
        {
            Creates = [feature],
            Preconditions = [new FeatureEditPrecondition { ObjectId = 42, ExpectedMaxGeneration = 3 }]
        };
        var orderedSingleUpdate = new FeatureEditBatch
        {
            Operations = [FeatureEditOperation.Update(feature)]
        };
        var defaultPreconditions = new FeatureEditBatch
        {
            Creates = [feature],
            Preconditions = default
        };

        method.Invoke(null, [maxGenBatch]).Should().Be(IsolationLevel.ReadCommitted);
        method.Invoke(null, [orderedSingleUpdate]).Should().Be(IsolationLevel.ReadCommitted);
        method.Invoke(null, [defaultPreconditions]).Should().Be(IsolationLevel.RepeatableRead);
    }

    [Fact]
    public void BuildVersionedInsertSql_UsesExplicitOrGeneratedIdExpression()
    {
        var method = typeof(FeatureDataAccess).GetMethod("BuildVersionedInsertSql", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var dataAccess = CreateDataAccess();

        var explicitSql = (string)method.Invoke(dataAccess, ["ST_GeomFromEWKB($3)", "$5"])!;
        var generatedSql = (string)method.Invoke(dataAccess, ["ST_GeomFromEWKB($3)", "nextval(pg_get_serial_sequence('honua.features', 'objectid'))"])!;

        explicitSql.Should().Contain("$1, $2,").And.Contain("$5,");
        explicitSql.Should().NotContain("nextval(");
        generatedSql.Should().Contain("nextval(pg_get_serial_sequence('honua.features', 'objectid'))");
    }

    [Fact]
    public void ExpectedAbsenceHelpers_IncludeOrderedOperationUpdates()
    {
        var updatedIdsMethod = typeof(FeatureDataAccess).GetMethod("UpdatedObjectIds", BindingFlags.NonPublic | BindingFlags.Static)!;
        var versionGuardMethod = typeof(FeatureDataAccess).GetMethod("VersionGuardLock", BindingFlags.NonPublic | BindingFlags.Static)!;
        var updated = Feature.Create(99, null, ImmutableDictionary<string, object?>.Empty);
        var created = Feature.Create(100, null, ImmutableDictionary<string, object?>.Empty);

        var orderedUpdateBatch = new FeatureEditBatch
        {
            Operations = [FeatureEditOperation.Create(created), FeatureEditOperation.Update(updated)],
            ExpectedAbsences = [new ExpectedAbsence(new FeatureQuery())]
        };
        var orderedCreateOnlyBatch = new FeatureEditBatch
        {
            Operations = [FeatureEditOperation.Create(created)],
            ExpectedAbsences = [new ExpectedAbsence(new FeatureQuery())]
        };

        ((long[])updatedIdsMethod.Invoke(null, [orderedUpdateBatch])!).Should().Equal(99L);
        versionGuardMethod.Invoke(null, [orderedUpdateBatch]).Should().Be("FOR UPDATE");
        ((long[])updatedIdsMethod.Invoke(null, [orderedCreateOnlyBatch])!).Should().BeEmpty();
        versionGuardMethod.Invoke(null, [orderedCreateOnlyBatch]).Should().Be("FOR SHARE");
    }

    [Fact]
    public void BuildSelectQuery_WithTemporalFilterWithoutBounds_DoesNotLeakParameters()
    {
        var query = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "recorded_at",
                EndPropertyName = "ended_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = null,
                End = null
            }
        };

        var built = CreateQueryBuilder().BuildSelectQuery(1, query);

        built.WhereParameters.Should().BeEmpty();
        built.Sql.Should().NotContain("to_timestamp(").And.NotContain("::timestamptz");
    }

    [Fact]
    public void BuildBinsQuery_ExcludesNullNumericValuesAndRejectsNegativeLimit()
    {
        var qb = CreateQueryBuilder();
        var fixedOpen = new BinDefinition
        {
            Type = BinType.FixedInterval,
            Field = "price",
            IntervalStart = 0,
            IntervalSize = 10
        };
        var autoInterval = new BinDefinition
        {
            Type = BinType.AutoInterval,
            Field = "price",
            NumBins = 5
        };

        qb.BuildBinsQuery(1, new FeatureQuery(), fixedOpen).Sql.Should().Contain("IS NOT NULL");
        qb.BuildBinsQuery(1, new FeatureQuery(), autoInterval).Sql.Should().Contain("FROM ").And.Contain("AND NULLIF((attributes->>'price')::text, '')::numeric IS NOT NULL");

        var fixedAct = () => qb.BuildBinsQuery(1, new FeatureQuery { Limit = -1 }, fixedOpen);
        var autoAct = () => qb.BuildBinsQuery(1, new FeatureQuery { Limit = -1 }, autoInterval);
        fixedAct.Should().Throw<ArgumentOutOfRangeException>();
        autoAct.Should().Throw<ArgumentOutOfRangeException>();
    }
}
