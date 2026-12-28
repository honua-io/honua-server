// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Infrastructure;

namespace Honua.Db.Databricks.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class DatabricksSpatialFilterFallbackTests
{
    private static readonly byte[] PolygonWkb = [0x01, 0x03, 0x00, 0x00];

    private static DatabricksLayerMapping Mapping() => new()
    {
        LayerId = 1,
        Table = "parcels",
        Catalog = "main",
        Schema = "gis",
        GeometryColumn = "geom",
        PrimaryKeyColumn = "id",
        Srid = 4326,
        GeometryType = GeometryType.Polygon,
        AttributeColumns = ["name", "owner"],
    };

    [Theory]
    [InlineData(SpatialRelationship.Intersects, "st_intersects(`geom`, st_geomfromwkb(unhex(:geom0), 4326))")]
    [InlineData(SpatialRelationship.Contains, "st_contains(st_geomfromwkb(unhex(:geom0), 4326), `geom`)")]
    [InlineData(SpatialRelationship.Within, "st_within(st_geomfromwkb(unhex(:geom0), 4326), `geom`)")]
    [InlineData(SpatialRelationship.Disjoint, "st_disjoint(`geom`, st_geomfromwkb(unhex(:geom0), 4326))")]
    [InlineData(SpatialRelationship.EnvelopeIntersects, "st_intersects(st_envelope(`geom`), st_envelope(st_geomfromwkb(unhex(:geom0), 4326)))")]
    public void BuildSelect_SimpleEnvelopeWithoutBounds_FallsBackToGeometryPredicate(
        SpatialRelationship relationship,
        string expectedPredicate)
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: PolygonWkb,
                spatialRelationship: relationship,
                srid: 4326,
                isSimpleEnvelope: true)
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains(" WHERE ", statement.Sql, StringComparison.Ordinal);
        Assert.Contains(expectedPredicate, statement.Sql, StringComparison.Ordinal);
        var param = Assert.Single(statement.Parameters);
        Assert.Equal("geom0", param.Name);
        Assert.Equal("01030000", param.Value);
    }

    [Fact]
    public void AllQueryBuilders_SimpleEnvelopeWithoutBounds_NeverDropSpatialPredicate()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: PolygonWkb,
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true),
            OutStatistics =
            [
                new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "owner",
                    OutStatisticFieldName = "total"
                }
            ]
        };

        var select = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);
        var count = DatabricksFeatureQueryBuilder.BuildCount(Mapping(), query);
        var extent = DatabricksFeatureQueryBuilder.BuildExtent(Mapping(), query);
        var objectIds = DatabricksFeatureQueryBuilder.BuildObjectIds(Mapping(), query);
        var stats = DatabricksFeatureQueryBuilder.BuildStatistics(Mapping(), query);

        foreach (var statement in new[] { select, count, extent, objectIds, stats })
        {
            Assert.Contains("st_intersects(`geom`, st_geomfromwkb(unhex(:geom0), 4326))", statement.Sql, StringComparison.Ordinal);
            Assert.Single(statement.Parameters);
        }
    }

    [Fact]
    public void BuildSelect_SimpleEnvelopeWithPartialBounds_FallsBackToGeometryPredicate()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: PolygonWkb,
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true,
                envelopeMinX: -10,
                envelopeMinY: -5,
                envelopeMaxX: 10,
                envelopeMaxY: null)
        };

        var statement = DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query);

        Assert.Contains("st_intersects(`geom`, st_geomfromwkb(unhex(:geom0), 4326))", statement.Sql, StringComparison.Ordinal);
        Assert.Single(statement.Parameters);
    }

    [Fact]
    public void BuildSelect_SimpleEnvelopeWithoutBoundsAndEmptyWkb_FailsClosed()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: true)
        };

        AssertEmptyWkbRejected(query);
    }

    [Fact]
    public void BuildSelect_NonEnvelopeWithEmptyWkb_FailsClosed()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [],
                spatialRelationship: SpatialRelationship.Intersects,
                srid: 4326,
                isSimpleEnvelope: false)
        };

        AssertEmptyWkbRejected(query);
    }

    private static void AssertEmptyWkbRejected(FeatureQuery query)
    {
        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query));
        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildCount(Mapping(), query));
        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildExtent(Mapping(), query));
        Assert.Throws<ArgumentException>(() => DatabricksFeatureQueryBuilder.BuildObjectIds(Mapping(), query));
    }

    [Theory]
    [InlineData(SpatialRelationship.WithinDistance)]
    [InlineData(SpatialRelationship.BeyondDistance)]
    [InlineData(SpatialRelationship.NearestNeighbor)]
    [InlineData(SpatialRelationship.Crosses)]
    [InlineData(SpatialRelationship.Touches)]
    [InlineData(SpatialRelationship.Overlaps)]
    [InlineData(SpatialRelationship.Equals)]
    public void BuildSelect_SimpleEnvelopeWithoutBoundsAndUnsupportedGeometryRelationship_ThrowsNotSupported(
        SpatialRelationship relationship)
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: PolygonWkb,
                spatialRelationship: relationship,
                srid: 4326,
                isSimpleEnvelope: true,
                allowEnvelopeOnly: true)
        };

        Assert.Throws<NotSupportedException>(() => DatabricksFeatureQueryBuilder.BuildSelect(Mapping(), query));
    }
}
