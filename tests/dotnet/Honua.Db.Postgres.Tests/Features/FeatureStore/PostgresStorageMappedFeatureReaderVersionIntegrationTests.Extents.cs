// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderVersionIntegrationTests
{
    [Fact]
    public async Task GetExtentAsync_MixedGeometries_ChecksPerimeterOncePerNonPoint()
    {
        // Count actual PostGIS calls in this reader's search path without relying on query timings.
        await fixture.ExecuteAsync($$"""
            ALTER TABLE {{_schema}}.features ALTER COLUMN geometry TYPE geometry;
            INSERT INTO {{_schema}}.features VALUES
                (1,4,ST_GeomFromText('LINESTRING(-4 -2,8 9)',4326),'{}'),
                (1,5,ST_GeomFromText('POINT M (80 80 NaN)',4326),'{}'),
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
