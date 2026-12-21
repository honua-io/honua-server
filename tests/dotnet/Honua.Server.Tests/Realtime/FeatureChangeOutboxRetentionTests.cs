// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Server.Features.ControlPlane;
using Honua.Server.Tests.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Realtime;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class FeatureChangeOutboxRetentionTests(FeatureChangeDatabaseFixture database)
    : IClassFixture<FeatureChangeDatabaseFixture>
{
    private const int LayerId = 734390;
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);

    [IntegrationTheory(Timeout = 120000)]
    [InlineData(null)]
    [InlineData("configured_system_schema")]
    public async Task DeleteExpiredAsync_DispatchedRowsPastHistory_DeletesOnlyRowsTheChangeLogNoLongerReads(
        string? systemSchema)
    {
        await SeedOutboxAsync();
        try
        {
            var retention = new PostgresFeatureChangeOutboxRetention(
                new JobStoreDatabase(database.DataSource, systemSchema),
                Options.Create(new ControlPlaneRetentionOptions { FeatureChangeHistory = TimeSpan.FromDays(1) }),
                new SettableClock(Now));

            var deleted = await retention.DeleteExpiredAsync(100, CancellationToken.None);

            deleted.Should().Be(1);
            (await ReadRemainingEventIdsAsync()).Should().BeEquivalentTo(
                ["still-in-change-log", "recently-dispatched", "pending", "dead-lettered"]);
        }
        finally
        {
            await ExecuteAsync("""
                DELETE FROM honua.feature_change_outbox WHERE layer_id = @layer;
                DELETE FROM honua.feature_changes WHERE layer_id = @layer;
                """);
        }
    }

    private Task SeedOutboxAsync() => ExecuteAsync("""
        INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation, changed_at, event_id)
        VALUES (nextval('honua.sync_generation'), @layer, 2, 1, @now - interval '3 days', 'still-in-change-log');
        INSERT INTO honua.feature_change_outbox
            (service_id, layer_id, object_id, operation, protocol, request_id, event_id, event_payload, status, created_at, dispatched_at)
        VALUES ('outbox-retention', @layer, 1, 'insert', 'test', 'r1', 'compacted', '{}'::jsonb, 'dispatched', @now - interval '3 days', @now - interval '3 days'),
               ('outbox-retention', @layer, 2, 'insert', 'test', 'r2', 'still-in-change-log', '{}'::jsonb, 'dispatched', @now - interval '3 days', @now - interval '3 days'),
               ('outbox-retention', @layer, 3, 'insert', 'test', 'r3', 'recently-dispatched', '{}'::jsonb, 'dispatched', @now - interval '2 hours', @now - interval '1 hour'),
               ('outbox-retention', @layer, 4, 'insert', 'test', 'r4', 'pending', '{}'::jsonb, 'pending', @now - interval '3 days', NULL),
               ('outbox-retention', @layer, 5, 'insert', 'test', 'r5', 'dead-lettered', '{}'::jsonb, 'dead_lettered', @now - interval '3 days', NULL);
        """);

    private async Task<List<string>> ReadRemainingEventIdsAsync()
    {
        await using var command = database.DataSource.CreateCommand(
            "SELECT event_id FROM honua.feature_change_outbox WHERE layer_id = @layer");
        command.Parameters.AddWithValue("layer", LayerId);
        var eventIds = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            eventIds.Add(reader.GetString(0));
        }

        return eventIds;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = database.DataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("layer", LayerId);
        command.Parameters.AddWithValue("now", Now);
        await command.ExecuteNonQueryAsync();
    }
}
