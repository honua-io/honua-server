// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAsync_WebMercator_ChecksFiniteCoordinatesOnceBeforeClamping()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.mixed (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.mixed VALUES
                (1, 'north', ST_GeomFromText('POINT ZM (1 90 33 44)', 4326)),
                (2, 'south', ST_GeomFromText('MULTIPOINT ((0 -90), (0 1))', 4326)),
                (3, 'clipped', ST_GeomFromText('LINESTRING (1 0, 1 90)', 4326)),
                (4, 'invalid', ST_SetSRID(ST_MakePoint(1, 'Infinity'::float8), 4326)),
                (5, 'missing', NULL);
            """);

        var reader = CreateReader("mixed", Reads.OnePass);
        var query = new FeatureQuery { OutputSrid = 3857, Limit = 100, IncludeZ = true, IncludeM = true };
        var page = await reader.QueryAsync(1, query);

        page.Items.Select(item => item.Id).Should().Equal(1L, 2L, 3L, 4L, 5L);
        var wkb = new WKBReader();
        var north = wkb.Read(page.Items[0].Geometry!).Coordinate;
        north.Y.Should().BeApproximately(20037508.343, 0.001);
        north.Z.Should().Be(33);
        north.M.Should().Be(44);
        wkb.Read(page.Items[1].Geometry!).EnvelopeInternal.MinY.Should().BeApproximately(-20037508.343, 0.001);
        wkb.Read(page.Items[2].Geometry!).EnvelopeInternal.MaxY.Should().BeApproximately(20037508.343, 0.001);
        page.Items.Skip(3).Should().OnlyContain(item => item.Geometry == null);

        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_AsEWKB(", StringComparison.Ordinal));
        var guardCount = sql.Split("ST_3DPerimeter(", StringSplitOptions.None).Length - 1;
        guardCount.Should().Be(1,
            "the clamp reads the source many times but only needs one finite-geometry guard");
    }

    [IntegrationTheory]
    [InlineData(3857, null, "off")]
    [InlineData(4326, null, "on")]
    [InlineData(3857, 30, "on")]
    public async Task StreamRasterGeometryBatchesAsync_PointViewport_ScopesJitToStandaloneReprojection(
        int outputSrid, int? budgetSeconds, string expectedJit)
    {
        await fixture.ExecuteAsync($$"""
            CREATE VIEW {{_schema}}.observed_points AS
                SELECT id, name, CASE WHEN current_setting('jit') = '{{expectedJit}}' THEN geom END AS geom
                FROM {{_schema}}.points;
            """);
        var reader = CreateReader("observed_points", Reads.OnePass);
        var query = Viewport(49, 2) with
        {
            OutputSrid = outputSrid,
            ExcludeAttributes = true,
            Limit = null,
            Offset = 0,
            StatementBudget = budgetSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null
        };

        await using (var stream = reader.StreamRasterGeometryBatchesAsync(query, 5).GetAsyncEnumerator())
        {
            (await stream.MoveNextAsync()).Should().BeTrue();
            stream.Current.Should().HaveCount(5).And.OnlyContain(item => item.Geometry != null);
        }

        await AssertSessionRestoredAsync();
    }
}
