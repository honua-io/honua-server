// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Observability;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Observability;

public sealed partial class PostgresOpsHealthRollupStoreTests
{
    private const string Incident = "Unhealthy|0.6|9000|60";
    private const string Calm = "Healthy|0|20|0";
    private static readonly DateTimeOffset Hour = new(2026, 7, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset HourLeavesRetention = Hour + OpsHealthRollupRetentionPolicy.Default.OneMinuteRetention;
    private static readonly OpsHealthRollupTier[] CoarseTiers = [OpsHealthRollupTier.FiveMinute, OpsHealthRollupTier.Hourly];

    [IntegrationTest]
    public async Task DownsampleAndPrune_RepeatedAcrossRetentionBoundary_KeepsCoarseRowsOfEveryReplica()
        => await WithStoreAsync(async store =>
        {
            for (var minute = 0; minute < 60; minute++)
            {
                await store.WriteSampleAsync(minute is 5 or 6
                    ? IncidentSample("replica-a", Hour.AddMinutes(minute))
                    : CalmSample("replica-a", Hour.AddMinutes(minute)));
                await store.WriteSampleAsync(CalmSample("replica-b", Hour.AddMinutes(minute)));
            }

            var firstPass = HourLeavesRetention.AddMinutes(-10);
            await store.DownsampleAndPruneAsync(firstPass, OpsHealthRollupRetentionPolicy.Default);
            var complete = await ReadCoarseRowsAsync(store);
            complete.Should().HaveCount(2 * (12 + 1));

            for (var now = firstPass; now < HourLeavesRetention.AddMinutes(75); now = now.AddSeconds(160))
            {
                await store.DownsampleAndPruneAsync(now, OpsHealthRollupRetentionPolicy.Default);
                (await ReadCoarseRowsAsync(store)).Should().Equal(complete, "maintenance ran at {0:O}", now);
            }

            (await SummarizeAsync(store, OpsHealthRollupTier.Hourly, Hour)).Should().Be(Incident);
            (await SummarizeAsync(store, OpsHealthRollupTier.FiveMinute, Hour.AddMinutes(5))).Should().Be(Incident);
            (await store.ReadLatencyAsync(OpsHealthRollupTier.OneMinute, Hour, Hour.AddHours(1))).Should().BeEmpty();
        });

    [IntegrationTest]
    public async Task DownsampleAndPrune_ConcurrentWhenHourExpires_KeepsIncident()
        => await WithStoreAsync(async store =>
        {
            await store.WriteSampleAsync(IncidentSample("replica-a", Hour));
            await store.WriteSampleAsync(CalmSample("replica-a", Hour.AddMinutes(4)));

            await Task.WhenAll(Enumerable.Range(0, 4).Select(replica => store.DownsampleAndPruneAsync(
                HourLeavesRetention.AddMinutes(58 + replica), OpsHealthRollupRetentionPolicy.Default)));

            foreach (var tier in CoarseTiers)
            {
                (await SummarizeAsync(store, tier, Hour)).Should().Be(Incident, "{0}", tier);
            }
        });

    [IntegrationTest]
    public async Task DownsampleAndPrune_WhileAnotherReplicaRunsMaintenance_RollsUpSamplesWrittenMeanwhile()
        => await WithStoreAsync(async (store, schema) =>
        {
            await store.WriteSampleAsync(CalmSample("replica-a", Hour));
            await store.DownsampleAndPruneAsync(Hour.AddMinutes(1), OpsHealthRollupRetentionPolicy.Default);

            Task[] passes;
            await using (var connection = await fixture.DataSource.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var lockCoarseRows = new NpgsqlCommand(
                    $"SELECT 1 FROM \"{schema}\".ops_health_rollup_latency WHERE tier > 0 FOR UPDATE", connection, transaction);
                await lockCoarseRows.ExecuteNonQueryAsync();
                passes = [.. Enumerable.Range(2, 2).Select(minute =>
                    store.DownsampleAndPruneAsync(Hour.AddMinutes(minute), OpsHealthRollupRetentionPolicy.Default))];
                await WaitForBlockedSessionsAsync(passes.Length);
                await store.WriteSampleAsync(IncidentSample("replica-a", Hour.AddMinutes(1)));
                await transaction.CommitAsync();
            }

            await Task.WhenAll(passes);
            foreach (var tier in CoarseTiers)
            {
                (await SummarizeAsync(store, tier, Hour)).Should().Be(Incident, "{0}", tier);
            }
        });

    [IntegrationTest]
    public async Task DownsampleAndPrune_FirstPassAfterLongStop_IncludesSamplesWrittenSinceLastPass()
        => await WithStoreAsync(async store =>
        {
            await store.WriteSampleAsync(CalmSample("replica-a", Hour));
            await store.DownsampleAndPruneAsync(Hour.AddMinutes(1), OpsHealthRollupRetentionPolicy.Default);
            await store.WriteSampleAsync(IncidentSample("replica-a", Hour.AddMinutes(3)));

            foreach (var now in new[] { Hour.AddDays(3), Hour.AddDays(3).AddMinutes(5) })
            {
                await store.DownsampleAndPruneAsync(now, OpsHealthRollupRetentionPolicy.Default);
                foreach (var tier in CoarseTiers)
                {
                    (await SummarizeAsync(store, tier, Hour)).Should().Be(Incident, "{0} at {1:O}", tier, now);
                }
            }
        });

    [IntegrationTest]
    public async Task DownsampleAndPrune_LateSampleInsideRetention_UpdatesCoarseRows()
        => await WithStoreAsync(async store =>
        {
            var lateSampleAt = Hour.AddMinutes(58);
            await store.WriteSampleAsync(CalmSample("replica-a", Hour.AddMinutes(55)));
            await store.DownsampleAndPruneAsync(HourLeavesRetention.AddMinutes(30), OpsHealthRollupRetentionPolicy.Default);
            (await SummarizeAsync(store, OpsHealthRollupTier.Hourly, Hour)).Should().Be(Calm);

            await store.WriteSampleAsync(IncidentSample("replica-a", lateSampleAt));
            await store.DownsampleAndPruneAsync(HourLeavesRetention.AddMinutes(35), OpsHealthRollupRetentionPolicy.Default);

            (await SummarizeAsync(store, OpsHealthRollupTier.Hourly, Hour)).Should().Be(Incident);
            (await SummarizeAsync(store, OpsHealthRollupTier.FiveMinute, Hour.AddMinutes(55))).Should().Be(Incident);
        });

    [IntegrationTest]
    public async Task DownsampleAndPrune_SampleWrittenAfterItsHourWasPruned_DoesNotReplaceCoarseRows()
        => await WithStoreAsync(async store =>
        {
            await store.WriteSampleAsync(IncidentSample("replica-a", Hour));
            await store.DownsampleAndPruneAsync(HourLeavesRetention.AddHours(1), OpsHealthRollupRetentionPolicy.Default);

            await store.WriteSampleAsync(CalmSample("replica-a", Hour.AddMinutes(4)));
            await store.DownsampleAndPruneAsync(HourLeavesRetention.AddMinutes(65), OpsHealthRollupRetentionPolicy.Default);

            foreach (var tier in CoarseTiers)
            {
                (await SummarizeAsync(store, tier, Hour)).Should().Be(Incident, "{0}", tier);
            }
        });

    private async Task WaitForBlockedSessionsAsync(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var command = fixture.DataSource.CreateCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'");
        while ((long)(await command.ExecuteScalarAsync(timeout.Token))! < count)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private Task WithStoreAsync(Func<PostgresOpsHealthRollupStore, Task> test) => WithStoreAsync((store, _) => test(store));

    private async Task WithStoreAsync(Func<PostgresOpsHealthRollupStore, string, Task> test)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresOpsHealthRollupStoreTests));
        try
        {
            await EnsureSchemaAsync(schema);
            await test(new PostgresOpsHealthRollupStore(new TestConnectionProvider(fixture.DataSource, schema), schema), schema);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static OpsHealthRollupSample IncidentSample(string replicaId, DateTimeOffset capturedAt)
    {
        var sample = Sample(replicaId, capturedAt, ("FeatureServer", 100, 60, 500, 8000, 8900, 9000));
        return sample with { Vitals = sample.Vitals with { OverallStatus = "Unhealthy", ErrorRate = 0.6 } };
    }

    private static OpsHealthRollupSample CalmSample(string replicaId, DateTimeOffset capturedAt)
    {
        var sample = Sample(replicaId, capturedAt, ("FeatureServer", 100, 0, 5, 10, 15, 20));
        return sample with { Vitals = sample.Vitals with { ErrorRate = 0 } };
    }

    private static async Task<string> SummarizeAsync(PostgresOpsHealthRollupStore store, OpsHealthRollupTier tier, DateTimeOffset bucketStart)
    {
        var latency = (await store.ReadLatencyAsync(tier, bucketStart, bucketStart)).Single(row => row.ReplicaId == "replica-a").Point;
        var vitals = (await store.ReadVitalsAsync(tier, bucketStart, bucketStart)).Single(row => row.ReplicaId == "replica-a").Point;
        return FormattableString.Invariant($"{vitals.OverallStatus}|{vitals.ErrorRate}|{latency.MaxMs}|{latency.ErrorCount}");
    }

    private static async Task<List<string>> ReadCoarseRowsAsync(PostgresOpsHealthRollupStore store)
    {
        var rows = new List<string>();
        foreach (var tier in CoarseTiers)
        {
            var latency = await store.ReadLatencyAsync(tier, Hour, Hour.AddHours(1));
            var vitals = await store.ReadVitalsAsync(tier, Hour, Hour.AddHours(1));
            rows.AddRange(latency.Zip(vitals, (l, v) => FormattableString.Invariant(
                $"{tier}|{l.BucketStart:O}|{l.ReplicaId}|{l.Point.P95Ms:F3}|{l.Point.MaxMs}|{v.ReplicaId}|{v.Point.OverallStatus}|{v.Point.CacheHitRatio:F3}")));
        }

        return rows;
    }
}
