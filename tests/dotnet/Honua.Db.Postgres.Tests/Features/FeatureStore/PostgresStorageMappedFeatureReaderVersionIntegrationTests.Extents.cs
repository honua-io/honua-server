// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderVersionIntegrationTests
{
    [Fact]
    public async Task TryGetExtentAndCountAsync_SecuredBranch_ProjectsFilteredRowsAndCountsNullGeometryInOneRead()
    {
        await fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.features VALUES
                (1,5,NULL,'{"count":5,"tenant":"a"}'),
                (1,6,ST_SetSRID(ST_MakePoint(6,6),4326),'{"count":6,"tenant":"a"}');
            """);
        var provider = new FixtureConnectionProvider(fixture.ConnectionString);
        var reader = CreateReader(secured: true, connectionProvider: provider);
        var query = Branch with { ObjectIds = [1, 2, 3, 4, 5], OutputSrid = 3857 };
        var expectedExtent = await reader.GetExtentAsync(1, query);
        (expectedExtent?.SpatialReference).Should().Be(3857);
        var before = provider.OpenCount;

        var combined = reader.Should().BeAssignableTo<IFeatureExtentCountReader>().Which;
        var result = await combined.TryGetExtentAndCountAsync(1, query);

        provider.OpenCount.Should().Be(before + 1);
        result.Should().Be((expectedExtent, 2L));

        var allNull = await combined.TryGetExtentAndCountAsync(1, query with { ObjectIds = [5] });
        allNull.Should().Be(((FeatureExtent?)null, 1L));
        var empty = await combined.TryGetExtentAndCountAsync(1, query with { ObjectIds = [3] });
        empty.Should().Be(((FeatureExtent?)null, 0L));
    }

    [Fact]
    public async Task TryGetExtentAndCountAsync_DistinctQuery_DeclinesRowCountWithoutOpeningConnection()
    {
        var provider = new FixtureConnectionProvider(fixture.ConnectionString);
        var reader = CreateReader(connectionProvider: provider);
        var combined = reader.Should().BeAssignableTo<IFeatureExtentCountReader>().Which;

        var result = await combined.TryGetExtentAndCountAsync(1, new FeatureQuery { Distinct = true });

        result.Should().BeNull();
        provider.OpenCount.Should().Be(0);
    }

    [Fact]
    public async Task GetExtentAsync_MixedGeometries_ChecksPerimeterOncePerNonPoint()
    {
        // Count actual PostGIS calls in this reader's search path without relying on query timings.
        await fixture.ExecuteAsync($$"""
            ALTER TABLE {{_schema}}.features ALTER COLUMN geometry TYPE geometry;
            INSERT INTO {{_schema}}.features VALUES
                (1,4,ST_GeomFromText('LINESTRING(-4 -2,8 9)',4326),'{}'),
                (1,5,ST_SetSRID(ST_MakePointM(80,80,'Infinity'::float8),4326),'{}'),
                (1,6,NULL,'{}');
            CREATE SEQUENCE {{_schema}}.perimeter_calls;
            CREATE FUNCTION {{_schema}}.st_3dperimeter(geometry) RETURNS float8
            LANGUAGE plpgsql VOLATILE STRICT AS $body$
            BEGIN
                PERFORM nextval('{{_schema}}.perimeter_calls');
                RETURN public.st_3dperimeter($1);
            END;
            $body$;
            """);
        var path = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { SearchPath = $"{_schema},public" };
        var reader = CreateReader(connectionString: path.ConnectionString);

        var extent = await reader.GetExtentAsync(1, new FeatureQuery());
        var estimates = await reader.GetEstimatesAsync(1);

        extent.Should().Be(FeatureExtent.Create(-4, -2, 8, 9, 4326));
        estimates.Extent.Should().Be(extent);
        estimates.EstimatedCount.Should().Be(6);
        (await reader.GetExtentAsync(1, new FeatureQuery { ObjectIds = [6] })).Should().BeNull();

        await using var connection = await fixture.GetConnectionAsync(_schema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT last_value FROM perimeter_calls";
        (await command.ExecuteScalarAsync()).Should().Be(2L, "only the line needs a perimeter check in each aggregate");
    }
}
