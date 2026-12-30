// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class FeatureQueryBuilderAnalyticsTests
{
    [Fact]
    public void BuildClusterQuery_NearlyWorldWideEnvelope_UsesAdaptiveGroundPlane()
    {
        GeographicEnvelope.TryNormalize(-180, -10, 180, 10, out var normalized, out _).Should().BeTrue();
        normalized.CrossesAntimeridian.Should().BeFalse();
        AzimuthalGroundPlane.EnvelopeFitsOnePlane(
            normalized.West, normalized.East, normalized.South, normalized.North).Should().BeFalse();
        AzimuthalGroundPlane.EnvelopeFitsOnePlane(-170, 170, 0, 10).Should().BeFalse();
        AzimuthalGroundPlane.EnvelopeFitsOnePlane(179, -179, -1, 1).Should().BeFalse();

        var result = CreateQueryBuilder().BuildClusterQuery(1, CreateNearlyWorldWideEnvelopeQuery(), new ClusterQuery
        {
            Algorithm = ClusterAlgorithm.DbScan,
            Eps = 1000d,
            MinPoints = 2,
            DistanceUnit = DistanceUnit.Meters,
            ReturnHullPerCluster = false,
            MaxInputFeatures = 10
        });

        result.Sql.Should().NotContain("+lon_0=180");
        result.Sql.Should().Contain("lead(lon) OVER (ORDER BY lon)");
        result.Sql.Should().Contain("PARTITION BY plane_id");
    }

    [Fact]
    public void BuildBufferAndDensityQueries_NearlyWorldWideEnvelope_UseAdaptiveGroundPlane()
    {
        var queryBuilder = CreateQueryBuilder();
        var geoQuery = CreateNearlyWorldWideEnvelopeQuery();
        var bufferQuery = new BufferAggregateQuery
        {
            Distance = 1000d,
            Unit = DistanceUnit.Meters,
            Dissolve = false,
            MaxInputFeatures = 10
        };

        var geoBuffer = queryBuilder.BuildBufferAggregateQuery(layerId: 1, geoQuery, bufferQuery);
        var mercatorBuffer = queryBuilder.BuildBufferAggregateQuery(
            layerId: 1, geoQuery with { SpatialReferenceSrid = 3857 }, bufferQuery);
        var density = queryBuilder.BuildDensityQuery(layerId: 1, geoQuery, new DensityQuery
        {
            Mode = DensityBinningMode.SquareGrid,
            CellSizeMeters = 1000d,
            MaxInputFeatures = 10,
            MaxCells = 10
        });

        foreach (var sql in new[] { geoBuffer.Sql, mercatorBuffer.Sql, density.Sql })
        {
            sql.Should().NotContain("+lon_0=180");
            sql.Should().Contain("plane_extent AS (");
            sql.Should().Contain("lead(lon) OVER (ORDER BY lon)");
        }
    }

    private static FeatureQuery CreateNearlyWorldWideEnvelopeQuery() => new()
    {
        SpatialReferenceSrid = 4326,
        SpatialFilter = new SpatialFilter
        {
            Geometry = [0x01],
            Srid = 4326,
            SpatialRelationship = SpatialRelationship.EnvelopeIntersects,
            IsSimpleEnvelope = true,
            EnvelopeMinX = -180,
            EnvelopeMinY = -10,
            EnvelopeMaxX = 180,
            EnvelopeMaxY = 10
        }
    };
}
