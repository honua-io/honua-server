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
    [IntegrationTest]
    public async Task LoadAsync_AppendsWaitingForTheLoadThatCreatesTheirSchema_WriteIntoItsTable()
    {
        var schema = $"sink_race_{Guid.NewGuid():N}";
        try
        {
            await AssertAppendsWaitForTheCreatingLoadAsync(
                schema,
                $"SELECT pg_advisory_xact_lock(hashtextextended('honua-layer-sink:{schema}.new_target:batch:batch-0', 0))");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task LoadAsync_AppendsWaitingForTheLoadThatCreatesTheirTable_WriteIntoIt()
    {
        var schema = $"sink_race_{Guid.NewGuid():N}";
        try
        {
            await LoadAppendRowAsync(CreateSinkForSchema(schema), (schema, "earlier_target", 0));
            await AssertAppendsWaitForTheCreatingLoadAsync(
                schema, $"LOCK TABLE \"{schema}\".\"__honua_layer_sink_receipts\" IN SHARE MODE");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task AssertAppendsWaitForTheCreatingLoadAsync(string schema, string holdTheCreatingLoadSql)
    {
        await using var loaders = new WarmedLoaders(this, count: 4);
        await loaders.WarmAsync();
        await using var blocker = await fixture.DataSource.OpenConnectionAsync();
        await using var blockingTransaction = await blocker.BeginTransactionAsync();
        await using (var holdTheCreatingLoad = new NpgsqlCommand(holdTheCreatingLoadSql, blocker, blockingTransaction))
        {
            await holdTheCreatingLoad.ExecuteNonQueryAsync();
        }

        var loads = new List<Task<HonuaLayerSinkOutcome>>();
        foreach (var (index, sink) in loaders.Sinks.Index())
        {
            loads.Add(LoadAppendRowAsync(sink, (schema, "new_target", index)));
            await loaders.WaitUntilBlockedAsync(loads);
        }

        await blockingTransaction.RollbackAsync();
        var outcomes = await Task.WhenAll(loads).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.All(outcomes, outcome => Assert.Equal(1, outcome.FeaturesWritten));
        await using var check = new NpgsqlCommand($"SELECT count(*) FROM \"{schema}\".\"new_target\"", _connection);
        Assert.Equal((long)loads.Count, await check.ExecuteScalarAsync());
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

    private PostgresHonuaLayerSink CreateSinkForSchema(string schema) => CreateSinkForSchema(fixture.DataSource, schema);

    private static PostgresHonuaLayerSink CreateSinkForSchema(NpgsqlDataSource dataSource, string schema)
    {
        var customerTablesOnly = new ServiceCollection()
            .AddSingleton(Substitute.For<IServerOwnedTableCheck>())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        return new PostgresHonuaLayerSink(
            dataSource,
            customerTablesOnly,
            new PostgresSchemaConfiguration("honua", schema, [schema]));
    }

    private static async Task<HonuaLayerSinkOutcome> LoadAppendRowAsync(
        PostgresHonuaLayerSink sink, (string Schema, string Table, int Index) target)
    {
        var request = new HonuaLayerSinkRequest(
            target.Schema, target.Table, "geom", 4326, HonuaLayerLoadMode.Append, $"batch-{target.Index}", []);
        return await sink.LoadAsync(request, [Feature($$"""{"parcel_id":"P{{target.Index}}"}""")], CancellationToken.None);
    }

    // Each loader keeps one pooled connection that has already created a schema and prepared the sink's statements,
    // as a connection of a running server has.
    private sealed class WarmedLoaders : IAsyncDisposable
    {
        private const int LoadsThatPrepareEveryStatement = 3;

        private readonly PostgresHonuaLayerSinkUpsertTests _tests;
        private readonly string _applicationName = $"sink-race-{Guid.NewGuid():N}";
        private readonly string _warmSchema = $"sink_warm_{Guid.NewGuid():N}";
        private readonly NpgsqlDataSource[] _dataSources;

        public WarmedLoaders(PostgresHonuaLayerSinkUpsertTests tests, int count)
        {
            _tests = tests;
            var connectionString = new NpgsqlConnectionStringBuilder(tests.ConnectionString)
            {
                ApplicationName = _applicationName,
                MinPoolSize = 0,
                MaxPoolSize = 1,
                MaxAutoPrepare = 50,
                AutoPrepareMinUsages = 2,
            }.ConnectionString;
            _dataSources = [.. Enumerable.Range(0, count).Select(_ => NpgsqlDataSource.Create(connectionString))];
            Sinks = [.. _dataSources.Select(dataSource => CreateSinkForSchema(dataSource, _warmSchema))];
        }

        public IReadOnlyList<PostgresHonuaLayerSink> Sinks { get; }

        public async Task WarmAsync()
        {
            foreach (var (index, sink) in Sinks.Index())
            {
                for (var load = 0; load < LoadsThatPrepareEveryStatement; load++)
                {
                    await LoadAppendRowAsync(sink, ($"{_warmSchema}_{index}", "warm_target", load));
                }
            }
        }

        public async Task WaitUntilBlockedAsync(IReadOnlyCollection<Task<HonuaLayerSinkOutcome>> loads)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var blocked = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE application_name = @name AND wait_event_type = 'Lock'",
                _tests._connection);
            blocked.Parameters.AddWithValue("name", _applicationName);
            while ((long)(await blocked.ExecuteScalarAsync(timeout.Token))! < loads.Count)
            {
                if (loads.FirstOrDefault(load => load.IsCompleted) is { } finished)
                {
                    await finished;
                    Assert.Fail("A load finished before the creating load was released.");
                }

                await Task.Delay(50, timeout.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var (index, dataSource) in _dataSources.Index())
            {
                await dataSource.DisposeAsync();
                await _tests.DropSchemaAsync($"{_warmSchema}_{index}");
            }
        }
    }

    private string ConnectionString => fixture.ConnectionString;

    private Task DropSchemaAsync(string schema) => fixture.DropSchemaAsync(schema);
}
