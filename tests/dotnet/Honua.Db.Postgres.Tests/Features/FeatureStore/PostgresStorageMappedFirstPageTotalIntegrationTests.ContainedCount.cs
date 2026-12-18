// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task CountAsync_RectangleInterior_RechecksEdgesHolesAndRoundedBoxes()
    {
        _geometryType = MetadataV2GeometryType.Polygon;
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.areas AS
            SELECT id::bigint AS id, 'area' AS name, ST_GeomFromText(wkt, 4326) AS geom FROM (VALUES
                (1, 'POLYGON((0 0,1 0,1 1,0 1,0 0))'),
                (2, 'LINESTRING(-1 1,4 1)'),
                (3, 'LINESTRING(2.5 2.5,3 3)'),
                (4, 'LINESTRING(2.500000001 1,2.500000001 2)'),
                (5, 'LINESTRING(-0.500000001 1,-0.500000001 2)'),
                (6, 'POLYGON((-2 -2,4 -2,4 4,-2 4,-2 -2),(-1 -1,-1 3,3 3,3 -1,-1 -1))'),
                (7, 'LINESTRING(2.4 3,3 2.4)'),
                (8, 'POLYGON EMPTY'),
                (9, NULL)
            ) AS lines(id, wkt);
            """);
        var reader = CreateReader("areas", Reads.OnePass);
        var query = OrderedViewport(2, 2);
        (await reader.CountAsync(1, query)).Should().Be(3);
        var ids = new List<long>();
        await foreach (var feature in reader.StreamFeaturesAsync(1, query))
        {
            ids.Add(feature.Id);
        }
        ids.Should().Equal(1L, 2L, 3L);
        var statements = await PreparedStatementsAsync();
        var optimized = statements.Single(statement => statement.Contains(" @ ST_MakeEnvelope(", StringComparison.Ordinal));
        optimized.Should().Contain("COUNT(*)").And.Contain("OR ST_Intersects(");
    }

    [IntegrationTest]
    public async Task CountAsync_InteriorWithMismatchedSrid_RetainsPostgisError()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines AS
            SELECT 1 AS id, 'other' AS name, ST_GeomFromText('LINESTRING(0 0,1 1)', 3857) AS geom;
            """);
        var reader = CreateReader("lines", Reads.OnePass);
        Func<Task> count = () => reader.CountAsync(1, OrderedViewport(2, 2));
        await count.Should().ThrowAsync<PostgresException>().WithMessage("*mixed SRID*");
    }

    [IntegrationTest]
    public async Task CountAsync_DisjointMismatchedSridWithoutIndex_RetainsPostgisError()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines AS
            SELECT 1 AS id, 'other' AS name, ST_GeomFromText('LINESTRING(4 4,5 5)', 3857) AS geom;
            """);
        var reader = CreateReader("lines", Reads.OnePass);
        var query = OrderedViewport(2, 2);
        Func<Task> original = () => reader.CountAsync(1, query with { Offset = 1 });
        await original.Should().ThrowAsync<PostgresException>().WithMessage("*mixed SRID*");
        Func<Task> count = () => reader.CountAsync(1, query);
        await count.Should().ThrowAsync<PostgresException>().WithMessage("*mixed SRID*");
    }

    [IntegrationTest]
    public async Task CountAsync_InteriorWithNonFiniteLine_UsesPostgisIntersection()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines AS
            SELECT 1 AS id, 'bad' AS name, ST_GeomFromText('LINESTRING(NaN NaN,1 1)', 4326) AS geom;
            """);
        var reader = CreateReader("lines", Reads.OnePass);
        // Different GEOS versions can reject the NaN or return a result.
        // Compare with the unoptimized predicate on this same database.
        var query = OrderedViewport(2, 2);
        long expected;
        try
        {
            expected = await reader.CountAsync(1, query with { Offset = 1 });
        }
        catch (PostgresException ex)
        {
            Func<Task> count = () => reader.CountAsync(1, query);
            (await count.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should().Be(ex.MessageText);
            return;
        }

        (await reader.CountAsync(1, query)).Should().Be(expected);
        (await PreparedStatementsAsync()).Should().Contain(sql =>
            sql.Contains("ST_Length(") && sql.Contains("OR ST_Intersects("));
    }

    [IntegrationTest]
    public async Task CountAsync_NoRepresentableInterior_UsesOnlyFullIntersection()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(2, 2);
        var filter = query.SpatialFilter!.Value with { EnvelopeMinX = -0.01, EnvelopeMaxX = -0.00999999999 };
        (await reader.CountAsync(1, query with { SpatialFilter = filter })).Should().Be(3);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains(" @ ST_MakeEnvelope(", StringComparison.Ordinal));
    }
}
