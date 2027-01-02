// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Geoprocessing;

public sealed partial class PostgresHonuaLayerSinkUpsertTests
{
    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_ConcurrentAppendLoadsIntoANewTable_SucceedWithoutDdlRace(bool schemaAlreadyLoaded)
    {
        var freshSchema = $"sink_race_{Guid.NewGuid():N}";
        try
        {
            var sink = CreateSinkForSchema(freshSchema);
            if (schemaAlreadyLoaded)
            {
                await LoadAppendRowAsync(sink, (freshSchema, "earlier_target", 0));
            }

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 6)
                .Select(index => LoadConcurrentAppendRowAsync(sink, (freshSchema, index), gate.Task))
                .ToArray();

            gate.SetResult();
            var outcomes = await Task.WhenAll(tasks);

            Assert.All(outcomes, outcome => Assert.Equal(1, outcome.FeaturesWritten));
            await using var check = new NpgsqlCommand($"SELECT count(*)::bigint FROM \"{freshSchema}\".\"new_append_target\"", _connection);
            Assert.Equal(6L, (long)(await check.ExecuteScalarAsync())!);
        }
        finally
        {
            await fixture.DropSchemaAsync(freshSchema);
        }
    }

    [IntegrationTest]
    public async Task LoadAsync_WhileAnotherLoadIntoTheSchemaIsBlocked_LoadsADifferentTable()
    {
        var schema = $"sink_parallel_{Guid.NewGuid():N}";
        try
        {
            var sink = CreateSinkForSchema(schema);
            await LoadAppendRowAsync(sink, (schema, "busy_target", 0));
            await LoadAppendRowAsync(sink, (schema, "free_target", 0));
            await using var blocker = await fixture.DataSource.OpenConnectionAsync();
            await using var blockingTransaction = await blocker.BeginTransactionAsync();
            await using (var lockTable = new NpgsqlCommand(
                $"LOCK TABLE \"{schema}\".\"busy_target\" IN EXCLUSIVE MODE", blocker, blockingTransaction))
            {
                await lockTable.ExecuteNonQueryAsync();
            }

            var blockedLoad = LoadAppendRowAsync(sink, (schema, "busy_target", 1));
            await WaitForBlockedWriterAsync($"\"{schema}\".\"busy_target\"");

            var outcome = await LoadAppendRowAsync(sink, (schema, "free_target", 1)).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(1, outcome.FeaturesWritten);
            Assert.False(blockedLoad.IsCompleted);
            await blockingTransaction.RollbackAsync();
            Assert.Equal(1, (await blockedLoad).FeaturesWritten);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task WaitForBlockedWriterAsync(string table)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var waiting = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted AND relation = @table::regclass)", _connection);
        waiting.Parameters.AddWithValue("table", table);
        while (!(bool)(await waiting.ExecuteScalarAsync(timeout.Token))!)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private PostgresHonuaLayerSink CreateSinkForSchema(string schema)
    {
        var customerTablesOnly = new ServiceCollection()
            .AddSingleton(Substitute.For<IServerOwnedTableCheck>())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        return new PostgresHonuaLayerSink(
            fixture.DataSource,
            customerTablesOnly,
            new PostgresSchemaConfiguration("honua", schema, [schema]));
    }

    private static async Task<HonuaLayerSinkOutcome> LoadConcurrentAppendRowAsync(
        PostgresHonuaLayerSink sink, (string Schema, int Index) target, Task startGate)
    {
        await startGate;
        return await LoadAppendRowAsync(sink, (target.Schema, "new_append_target", target.Index));
    }

    private static async Task<HonuaLayerSinkOutcome> LoadAppendRowAsync(
        PostgresHonuaLayerSink sink, (string Schema, string Table, int Index) target)
    {
        var request = new HonuaLayerSinkRequest(
            target.Schema, target.Table, "geom", 4326, HonuaLayerLoadMode.Append, $"batch-{target.Index}", []);
        return await sink.LoadAsync(request, [Feature($$"""{"parcel_id":"P{{target.Index}}"}""")], CancellationToken.None);
    }
}
