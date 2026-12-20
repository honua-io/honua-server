// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class FeatureQueryBuilderKnnDistanceIntegrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private string _schema = null!;
    private static readonly byte[] OriginWkb = new WKBWriter().Write(new Point(0, 1));

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(FeatureQueryBuilderKnnDistanceIntegrationTests));
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.features (
                objectid bigint PRIMARY KEY,
                layer_id integer NOT NULL,
                geometry geometry(Point, 4326) NOT NULL,
                attributes jsonb NOT NULL);
            INSERT INTO {{_schema}}.features (objectid, layer_id, geometry, attributes) VALUES
                (1, 1, ST_SetSRID(ST_MakePoint(0.00, 1.0), 4326), '{"name":"near","secret":"s1","pub_id":101}'::jsonb),
                (2, 1, ST_SetSRID(ST_MakePoint(0.01, 1.0), 4326), '{"name":"mid","secret":"s2","pub_id":102}'::jsonb),
                (3, 1, ST_SetSRID(ST_MakePoint(0.02, 1.0), 4326), '{"name":"far","secret":"s3","pub_id":103}'::jsonb),
                (4, 2, ST_SetSRID(ST_MakePoint(0.00, 1.0), 4326), '{"name":"other-layer","secret":"s4","pub_id":201}'::jsonb);
            """);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTheory]
    [InlineData("default")]
    [InlineData("gml")]
    [InlineData("geojson")]
    [InlineData("kml")]
    public async Task ExecuteKnnWithDistanceAndProjection_BindsDistanceAndAttributesCorrectly(string format)
    {
        var (builder, dataAccess) = CreateHarness();
        var query = CreateKnnProjectionQuery();

        var attributes = format switch
        {
            "default" => (await dataAccess.ExecuteSelectQueryAsync(
                builder.BuildSelectQuery(1, query), query, 1, CancellationToken.None))
                .Select(f => (f.Id, f.Attributes)).ToArray(),
            "gml" => (await dataAccess.ExecuteSelectGmlQueryAsync(
                builder.BuildSelectGmlQuery(1, query), query, 1, CancellationToken.None))
                .Select(f => (f.Id, f.Attributes)).ToArray(),
            "geojson" => (await dataAccess.ExecuteSelectGeoJsonQueryAsync(
                builder.BuildSelectGeoJsonQuery(1, query), query, 1, CancellationToken.None))
                .Select(f => (f.Id, f.Attributes)).ToArray(),
            "kml" => (await dataAccess.ExecuteSelectKmlQueryAsync(
                builder.BuildSelectKmlQuery(1, query), query, 1, CancellationToken.None))
                .Select(f => (f.Id, f.Attributes)).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };

        attributes.Select(item => item.Id).Should().Equal(1L, 2L, 3L);
        attributes.Select(item => item.Attributes["name"]?.ToString()).Should().Equal("near", "mid", "far");
        attributes.Should().OnlyContain(item => !item.Attributes.ContainsKey("secret"));
        var distances = attributes
            .Select(item => Convert.ToDouble(item.Attributes["distance"], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        distances.Should().BeInAscendingOrder();
        distances[0].Should().BeApproximately(0.0, 0.01);
        distances[1].Should().BeGreaterThan(1000.0);
        distances[2].Should().BeGreaterThan(distances[1]);
    }

    [IntegrationTest]
    public async Task ExecuteRawGeoJsonKnnWithDistanceAndProjection_BindsDistanceAndMasksSecret()
    {
        var (builder, dataAccess) = CreateHarness();
        var query = CreateKnnProjectionQuery();

        var features = await dataAccess.ExecuteSelectRawGeoJsonQueryAsync(
            builder.BuildSelectRawGeoJsonQuery(1, query), query, 1, CancellationToken.None);

        features.Select(f => f.Id).Should().Equal(1L, 2L, 3L);
        features.Select(f => f.PublicIdJson).Should().Equal("101", "102", "103");
        var names = new List<string?>();
        foreach (var feature in features)
        {
            using var doc = JsonDocument.Parse(feature.PropertiesJson!);
            doc.RootElement.TryGetProperty("secret", out _).Should().BeFalse();
            doc.RootElement.TryGetProperty("pub_id", out _).Should().BeFalse();
            names.Add(doc.RootElement.GetProperty("name").GetString());
        }

        names.Should().Equal("near", "mid", "far");
    }

    private static FeatureQuery CreateKnnProjectionQuery()
        => new()
        {
            SpatialReferenceSrid = 4326,
            OutFields = ["name", "secret"],
            EnforcedMaskedFields = ["secret"],
            PublicIdAttributeName = "pub_id",
            SpatialFilter = SpatialFilter.CreateKnnFilter(OriginWkb, count: 3, returnDistance: true, srid: 4326)
        };

    private (FeatureQueryBuilder Builder, FeatureDataAccess DataAccess) CreateHarness()
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (DbConnection)await fixture.DataSource.OpenConnectionAsync(call.Arg<CancellationToken>()));
        var pools = new DefaultObjectPoolProvider();
        var geometry = new GeometryProcessor();
        var builder = new FeatureQueryBuilder(
            pools.Create(new Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy()),
            geometry,
            _schema);
        var dataAccess = new FeatureDataAccess(new FeatureDataAccessDependencies(
            provider,
            geometry,
            Substitute.For<IFeatureCacheManager>(),
            pools.Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
            null,
            NullLogger<FeatureDataAccess>.Instance,
            null,
            null,
            null,
            _schema));
        return (builder, dataAccess);
    }
}
