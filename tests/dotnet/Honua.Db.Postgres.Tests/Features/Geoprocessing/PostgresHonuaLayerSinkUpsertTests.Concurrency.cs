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
    public async Task LoadAsync_ConcurrentFirstTimeAppendLoadsIntoFreshSchemaAndNewTable_SucceedWithoutDdlRace()
    {
        var freshSchema = $"sink_race_{Guid.NewGuid():N}";
        try
        {
            var customerTablesOnly = new ServiceCollection()
                .AddSingleton(Substitute.For<IServerOwnedTableCheck>())
                .BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>();
            var sink = new PostgresHonuaLayerSink(
                fixture.DataSource,
                customerTablesOnly,
                new PostgresSchemaConfiguration("honua", freshSchema, [freshSchema]));

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = Enumerable.Range(0, 6).Select(async index =>
            {
                await gate.Task;
                var request = new HonuaLayerSinkRequest(
                    freshSchema,
                    "new_append_target",
                    "geom",
                    4326,
                    HonuaLayerLoadMode.Append,
                    $"batch-{index}",
                    []);
                return await sink.LoadAsync(
                    request,
                    [Feature($$"""{"parcel_id":"P{{index}}"}""")],
                    CancellationToken.None);
            }).ToArray();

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
}
