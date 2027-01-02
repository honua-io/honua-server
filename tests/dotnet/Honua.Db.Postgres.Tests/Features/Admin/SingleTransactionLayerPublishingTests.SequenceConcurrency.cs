// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task PublishLayerAsync_ConcurrentPublishesWithLaggingSequence_AssignDistinctMonotonicLayerIds()
    {
        // Each conflict means another publish committed, so this many publishes never run out of attempts.
        const int tableCount = PostgreSqlLayerPublishingService.MetadataGraphConflictAttempts;
        var seededId = await SeedLaggingSequenceScenarioAsync(tableCount);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, tableCount)
            .Select(index => PublishSequenceRaceTableAsync(index, gate.Task))
            .ToArray();

        gate.SetResult();
        var published = await Task.WhenAll(tasks);

        try
        {
            var ids = published.Select(item => item.StorageLayerId).ToArray();
            ids.Should().OnlyHaveUniqueItems();
            ids.Should().OnlyContain(id => id > seededId);
            var sequenceLast = await ReadScalarLongAsync("SELECT last_value FROM honua.layers_layer_id_seq", _ => { });
            sequenceLast.Should().BeGreaterThanOrEqualTo(ids.Max());
        }
        finally
        {
            await CleanupSequenceRaceServicesAsync(tableCount);
        }
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_WhileAnotherPublishIsStillCopying_ReservesItsOwnLayerId()
    {
        const int tableCount = 2;
        var seededId = await SeedLaggingSequenceScenarioAsync(tableCount);
        await using var blocker = new NpgsqlConnection(ConnectionString());
        await blocker.OpenAsync();
        await using var blockingTransaction = await blocker.BeginTransactionAsync();
        await using (var blockCopies = new NpgsqlCommand("LOCK TABLE honua.features IN SHARE MODE", blocker, blockingTransaction))
        {
            await blockCopies.ExecuteNonQueryAsync();
        }

        var publishes = Enumerable.Range(0, tableCount)
            .Select(index => PublishSequenceRaceTableAsync(index, Task.CompletedTask))
            .ToArray();
        try
        {
            await WaitForSequenceAsync(seededId + tableCount);

            publishes.Should().OnlyContain(publish => !publish.IsCompleted);
        }
        finally
        {
            await blockingTransaction.RollbackAsync();
            await Task.WhenAll(publishes);
            await CleanupSequenceRaceServicesAsync(tableCount);
        }
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_WhileAnotherPublishRepairsTheSequence_WaitsForIt()
    {
        const int tableCount = 2;
        await SeedLaggingSequenceScenarioAsync(tableCount);
        await using var blocker = new NpgsqlConnection(ConnectionString());
        await blocker.OpenAsync();
        await using var blockingTransaction = await blocker.BeginTransactionAsync();
        // Blocks setval and nextval but still lets a publish read the sequence.
        await using (var blockSequenceChanges = new NpgsqlCommand(
            "ALTER SEQUENCE honua.layers_layer_id_seq OWNED BY honua.layers.layer_id", blocker, blockingTransaction))
        {
            await blockSequenceChanges.ExecuteNonQueryAsync();
        }

        var publishes = Enumerable.Range(0, tableCount)
            .Select(index => PublishSequenceRaceTableAsync(index, Task.CompletedTask))
            .ToArray();
        try
        {
            (await ReadBlockedLockTypesAsync(tableCount)).Should().Be("advisory,relation");
        }
        finally
        {
            await blockingTransaction.RollbackAsync();
            await Task.WhenAll(publishes);
            await CleanupSequenceRaceServicesAsync(tableCount);
        }

        (await Task.WhenAll(publishes)).Select(static layer => layer.StorageLayerId).Should().OnlyHaveUniqueItems();
    }

    // What the blocked publishes wait for: the sequence itself, or the advisory lock that guards its repair.
    private async Task<string?> ReadBlockedLockTypesAsync(int blockedCount)
    {
        const string blockedLocks = """
            FROM pg_locks
            WHERE NOT granted
              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND (locktype = 'advisory' OR relation = 'honua.layers_layer_id_seq'::regclass)
            """;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await ReadScalarLongAsync($"SELECT COUNT(*) {blockedLocks}", _ => { }) < blockedCount)
        {
            await Task.Delay(50, timeout.Token);
        }

        return await ReadScalarStringAsync($"SELECT string_agg(locktype, ',' ORDER BY locktype) {blockedLocks}", _ => { });
    }

    private async Task WaitForSequenceAsync(int layerId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await ReadScalarLongAsync("SELECT last_value FROM honua.layers_layer_id_seq", _ => { }) < layerId)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private async Task<int> SeedLaggingSequenceScenarioAsync(int tableCount)
    {
        for (var i = 0; i < tableCount; i++)
        {
            await fixture.ExecuteAsync($"""
                CREATE TABLE "{_schema}".seq_race_{i} (id integer PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326));
                INSERT INTO "{_schema}".seq_race_{i} VALUES (1, 'Row {i}', ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326));
                """);
        }

        // Above every id handed out so far: reusing one would pick up feature rows an earlier test left behind.
        var highestUsedId = await ReadScalarLongAsync(
            "SELECT GREATEST((SELECT COALESCE(MAX(layer_id), 0) FROM honua.layers), (SELECT last_value FROM honua.layers_layer_id_seq))",
            _ => { });
        var seededId = (int)highestUsedId + 500;
        _seededLayerIds.Add(seededId);
        await fixture.ApplyGlobalSeedSqlAsync("""
            INSERT INTO honua.layers (
                layer_id, layer_name, table_schema, table_name, primary_key_column,
                geometry_column, geometry_type, srid, storage_srid, enabled)
            VALUES (@layerId, 'Seeded Gap Row', @schema, 'seeded_gap_table', 'id', 'geom', 'Point', 4326, 4326, true);
            """, command =>
        {
            command.Parameters.AddWithValue("layerId", seededId);
            command.Parameters.AddWithValue("schema", _schema);
        });
        return seededId;
    }

    private async Task<PublishedLayerSummary> PublishSequenceRaceTableAsync(int index, Task startGate)
    {
        var (publisher, _) = CreatePublisher();
        await startGate;
        return await publisher.PublishLayerAsync(ConnectionString(), new LayerPublishRequest
        {
            Schema = _schema,
            Table = $"seq_race_{index}",
            LayerName = $"SeqRace {index}",
            ServiceName = $"{_serviceName}_{index}",
            PrimaryKey = "id",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            Enabled = true
        });
    }

    private Task CleanupSequenceRaceServicesAsync(int tableCount)
    {
        var services = Enumerable.Range(0, tableCount).Select(index => $"{_serviceName}_{index}").ToArray();
        return fixture.ApplyGlobalSeedSqlAsync("""
            DELETE FROM honua.layer_fields WHERE layer_id IN (SELECT layer_id FROM honua.service_layers WHERE service_name = ANY(@services));
            DELETE FROM honua.service_layers WHERE service_name = ANY(@services);
            DELETE FROM honua.services WHERE service_name = ANY(@services);
            """, command => command.Parameters.AddWithValue("services", services));
    }
}
