// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_TwoCopiesRemoved_CountsBoth()
    {
        var (publisher, _) = CreatePublisher();
        await RecordCopyAsync(await SeedCopiedRowsAsync(rowCount: 1), WellAbandoned);
        await RecordCopyAsync(await SeedCopiedRowsAsync(rowCount: 1), WellAbandoned);
        await RecordCopyAsync(await SeedCopiedRowsAsync(rowCount: 1), TimeSpan.Zero);
        var counted = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter == PerformanceMetrics.Meter && instrument.Name == AbandonedLayerCopyMetrics.ReclaimedCounterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => Interlocked.Add(ref counted, measurement));
        listener.Start();

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        counted.Should().Be(2);
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_WhileAPublishOfTheSameViewRuns_DoesNotLockTheFeaturesTableFirst()
    {
        var (publisher, _) = CreatePublisher();
        const string view = "parcels_shared_points";
        var layerId = await SeedCopiedRowsAsync(rowCount: 1);
        await CreateGlobalIdIndexAsync(layerId);
        await RecordCopyAsync(layerId, WellAbandoned, new() { GlobalIdField = "globalid", ViewName = view });
        await using var publishing = await fixture.DataSource.OpenConnectionAsync();
        await using var publish = await publishing.BeginTransactionAsync();
        await ExecuteInAsync(publish, $"SELECT pg_advisory_xact_lock(hashtextextended('{publisher.LayersTable}:' || lower('{_schema}.{view}'), 0))");

        var reclaim = publisher.ReclaimAbandonedCopiesAsync(ConnectionString());
        await WaitUntilAnAdvisoryLockIsAwaitedAsync(reclaim);
        await ExecuteInAsync(publish, "SET LOCAL lock_timeout = '1s'; LOCK TABLE honua.features IN ROW EXCLUSIVE MODE");
        await publish.CommitAsync();

        await reclaim;
    }

    private async Task WaitUntilAnAdvisoryLockIsAwaitedAsync(Task reclaim)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await ReadScalarLongAsync("SELECT COUNT(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted", _ => { }) == 0)
        {
            reclaim.IsCompleted.Should().BeFalse("the cleanup must wait for the publish of the view");
            await Task.Delay(TimeSpan.FromMilliseconds(50), limit.Token);
        }
    }

    private static async Task ExecuteInAsync(NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        await command.ExecuteNonQueryAsync();
    }
}
