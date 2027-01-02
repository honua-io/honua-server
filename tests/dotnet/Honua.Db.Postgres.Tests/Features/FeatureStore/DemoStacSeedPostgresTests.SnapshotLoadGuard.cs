// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class DemoStacSeedPostgresTests
{
    [IntegrationTest]
    public async Task Apply_MissingFeatureRelation_RecoversSnapshotLoadGuardedTrigger()
    {
        var connectionString = await fixture.CreateIsolatedDatabaseAsync(
            nameof(Apply_MissingFeatureRelation_RecoversSnapshotLoadGuardedTrigger));
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString).Database!;

        try
        {
            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            await CreateMetadataV2TablesAsync(dataSource);
            await CreateChangeTrackingTablesAsync(dataSource);
            await InstallCurrentChangeTrackingFunctionsAsync(dataSource);

            var seed = RenderSeed(injectFailure: false);
            await ExecuteAsync(dataSource, seed);

            await ExecuteAsync(dataSource, SnapshotLoadInsertSql);
            (await ScalarInt64Async(dataSource, SnapshotLoadChangeCountSql))
                .Should().Be(0, "snapshot loads must skip per-row feature_changes writes after recovery");

            await ExecuteAsync(dataSource, NormalInsertSql);
            (await ScalarInt64Async(dataSource, NormalInsertChangeCountSql))
                .Should().Be(1, "normal writes must still emit feature_changes rows after recovery");

            await ExecuteAsync(dataSource, ReplaceTriggerWithUnguardedDefinitionSql);
            Func<Task> rerunWithUnguardedTrigger = () => ExecuteAsync(dataSource, seed);
            var failure = await rerunWithUnguardedTrigger.Should().ThrowAsync<PostgresException>();
            failure.Which.SqlState.Should().Be("55000");
        }
        finally
        {
            await fixture.DropDatabaseAsync(databaseName);
        }
    }

    private const string SnapshotLoadInsertSql =
        """
        BEGIN;
        SET LOCAL honua.snapshot_load = 'on';
        INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
        VALUES (990501, 90810, NULL, '{"source":"snapshot-load-regression"}'::jsonb);
        COMMIT;
        """;

    private const string SnapshotLoadChangeCountSql =
        "SELECT count(*) FROM honua.feature_changes WHERE objectid = 990501";

    private const string NormalInsertSql =
        """
        INSERT INTO honua.features (objectid, layer_id, geometry, attributes)
        VALUES (990502, 90810, NULL, '{"source":"normal-write-regression"}'::jsonb);
        """;

    private const string NormalInsertChangeCountSql =
        "SELECT count(*) FROM honua.feature_changes WHERE objectid = 990502";

    private const string ReplaceTriggerWithUnguardedDefinitionSql =
        """
        DROP TRIGGER trigger_track_feature_changes ON honua.features;
        CREATE TRIGGER trigger_track_feature_changes
            AFTER INSERT OR UPDATE OR DELETE ON honua.features
            FOR EACH ROW
            EXECUTE FUNCTION honua.track_feature_changes();
        """;
}
