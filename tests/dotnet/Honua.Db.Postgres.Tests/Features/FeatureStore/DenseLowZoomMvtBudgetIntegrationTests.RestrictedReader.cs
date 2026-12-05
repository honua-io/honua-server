// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class DenseLowZoomMvtBudgetIntegrationTests
{
    [IntegrationTest]
    public async Task GetMvtTile_ReaderWithoutPostgisTypmodHelperPrivilege_PreservesBudgetAndTransaction()
    {
        var provider = new FixtureConnectionProvider(_fixture.ConnectionString);
        await PostgresMutationTransaction.ExecuteAsync<bool>(provider, async () =>
        {
            await using var lease = await provider.OpenNpgsqlConnectionAsync();
            var role = "tile_reader_" + Guid.NewGuid().ToString("N");
            await using var command = new NpgsqlCommand($"""
                DELETE FROM {_schema}.dense_features WHERE ST_GeometryType(geom) <> 'ST_Point';
                ALTER TABLE {_schema}.dense_features ALTER COLUMN geom TYPE geometry(Point,4326);
                CREATE ROLE {role};
                GRANT USAGE ON SCHEMA {_schema} TO {role};
                GRANT SELECT ON {_schema}.dense_features TO {role};
                REVOKE EXECUTE ON FUNCTION postgis_typmod_type(integer) FROM PUBLIC;
                SET LOCAL ROLE {role};
                """, lease.Connection, lease.Transaction);
            await command.ExecuteNonQueryAsync();
            command.CommandText = "SELECT has_function_privilege('postgis_typmod_type(integer)', 'execute')";
            (await command.ExecuteScalarAsync()).Should().Be(false);

            var reader = CreateReader(provider, MetadataV2GeometryType.Point);
            await Assert.ThrowsAsync<TileSizeLimitExceededException>(() =>
                reader.GetMvtTileAsync(1, 0, 0, 0, new FeatureQuery { OutputSrid = 4326 }, Options,
                    new TileLimits { MaxTileSize = 1, MaxFeaturesPerTile = 1000 }));
            command.CommandText = "SELECT 1";
            (await command.ExecuteScalarAsync()).Should().Be(1);
            return false;
        }, static _ => false, CancellationToken.None);
    }
}
