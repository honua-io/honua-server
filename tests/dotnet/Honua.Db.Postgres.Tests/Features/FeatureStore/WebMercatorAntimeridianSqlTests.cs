// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
[Protocol(ProtocolNames.TestQuality)]
[Operation(Operations.Project)]
public sealed class WebMercatorAntimeridianSqlTests(PostgresFixture fixture)
{
    private const double DegreeMeters = 20037508.342789244 / 180d;

    // Expected holds the longitudes of each part, west to east.
    [IntegrationTheory]
    [InlineData("POLYGON((179 0,181 0,181 1,179 1,179 0))", new[] { -180d, -179d, 179d, 180d })]
    [InlineData("LINESTRING(-181 0,-179 0)", new[] { -180d, -179d, 179d, 180d })]
    [InlineData("LINESTRING(190 0,200 1)", new[] { -170d, -160d })]
    [InlineData("LINESTRING(179 0,180 0,180 5,181 5)", new[] { -180d, -179d, 179d, 180d })]
    [InlineData("LINESTRING Z(170 0 1,190 0 1)", new[] { -180d, -170d, 170d, 180d })]
    [InlineData("POLYGON ZM((170 0 1 2,190 0 1 2,190 5 1 2,170 5 1 2,170 0 1 2))", new[] { -180d, -170d, 170d, 180d })]
    [InlineData("POLYGON((-180.0000000001 0,-170 0,-170 5,-180.0000000001 5,-180.0000000001 0))", new[] { -180d, -170d })]
    [InlineData("POLYGON((170 86,190 86,190 88,170 88,170 86))", new double[0])]
    [InlineData("LINESTRING(10 0,20 1)", new[] { 10d, 20d })]
    [InlineData("POLYGON((-200 0,200 0,200 1,-200 1,-200 0))", new[] { -180d, 180d })]
    public async Task GeographicShapePastTheAntimeridian_IsMovedToTheOtherEdge(string wkt, double[] expected)
    {
        var expression = DatumTransformSql.BuildTransformExpression("ST_GeomFromText(@wkt, 4326)", 3857, selection: null, fromSrid: 4326);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ST_AsBinary({expression})";
        command.Parameters.AddWithValue("wkt", wkt);

        var projected = new WKBReader().Read((byte[])(await command.ExecuteScalarAsync())!);

        projected.Should().NotBeOfType<GeometryCollection>();
        var edges = Enumerable.Range(0, projected.IsEmpty ? 0 : projected.NumGeometries)
            .Select(part => projected.GetGeometryN(part).EnvelopeInternal)
            .OrderBy(part => part.MinX)
            .SelectMany(part => new[] { part.MinX / DegreeMeters, part.MaxX / DegreeMeters })
            .ToArray();
        edges.Should().HaveCount(expected.Length);
        edges.Zip(expected).Should().OnlyContain(pair => Math.Abs(pair.First - pair.Second) < 1e-6);
    }
}
