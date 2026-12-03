// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.EmbedGovernance.Domain;
using Honua.Server.Features.Admin.EmbedGovernance;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.ApiKeyManagement)]
public sealed class PostgresEmbedAnalyticsStoreTests(DatabaseFixtureAdapter database)
    : IClassFixture<DatabaseFixtureAdapter>
{
    private static readonly DateTimeOffset _start = DateTimeOffset.UtcNow.AddHours(-1);

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task EventsIngestedAcrossTasks_AggregateTogetherAndSurviveRestart()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = new PostgresEmbedAnalyticsStore(harness.Database);
        var taskB = new PostgresEmbedAnalyticsStore(harness.Database);
        var east = View(_start.AddMinutes(2)) with
        {
            IntegrationId = "portal-east",
            TenantId = "county-b",
            ServiceId = "roads",
            LayerId = null
        };

        await taskA.IngestBatchAsync(
            [View(_start), View(_start.AddMinutes(1)) with { EventType = EmbedAnalyticsEventType.Search }],
            CancellationToken.None);
        await taskB.IngestAsync(east, CancellationToken.None);
        (await taskA.WriteQueuedAsync(CancellationToken.None)).Should().Be(2);
        (await taskB.WriteQueuedAsync(CancellationToken.None)).Should().Be(1);

        var restartedTask = new PostgresEmbedAnalyticsStore(harness.Database);

        var byEventType = await restartedTask.QueryAsync(
            new EmbedUsageQuery { GroupBy = EmbedUsageDimension.EventType }, CancellationToken.None);
        byEventType.Total.Should().Be(3);
        byEventType.Aggregates.Should().Equal(
            new EmbedUsageAggregate { Key = nameof(EmbedAnalyticsEventType.View), Count = 2 },
            new EmbedUsageAggregate { Key = nameof(EmbedAnalyticsEventType.Search), Count = 1 });

        var byLayer = await restartedTask.QueryAsync(
            new EmbedUsageQuery { GroupBy = EmbedUsageDimension.Layer }, CancellationToken.None);
        byLayer.Aggregates.Should().Equal(
            new EmbedUsageAggregate { Key = "0", Count = 2 },
            new EmbedUsageAggregate { Key = "(unknown)", Count = 1 });

        var filtered = await restartedTask.QueryAsync(new EmbedUsageQuery
        {
            GroupBy = EmbedUsageDimension.Integration,
            TenantId = "COUNTY-A",
            From = _start.AddSeconds(30),
            To = _start.AddMinutes(2)
        }, CancellationToken.None);
        filtered.Total.Should().Be(1);
        filtered.Aggregates.Should().ContainSingle()
            .Which.Should().Be(new EmbedUsageAggregate { Key = "portal-west", Count = 1 });
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/embed/policy")]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task PolicyDenials_PersistDenyReasonAndFilterByEventTypeAcrossTasks()
    {
        await using var harness = await CreateHarnessAsync();
        var taskA = new PostgresEmbedAnalyticsStore(harness.Database);
        var taskB = new PostgresEmbedAnalyticsStore(harness.Database);

        await taskA.IngestAsync(new EmbedAnalyticsEvent
        {
            EventType = EmbedAnalyticsEventType.PolicyDenial,
            IntegrationId = "partner-1",
            Origin = "https://untrusted.example.com",
            DenyReason = EmbedPolicyDenyReason.OriginNotAllowed,
            OccurredAt = DateTimeOffset.UtcNow
        }, CancellationToken.None);
        await taskA.WriteQueuedAsync(CancellationToken.None);

        var denials = await taskB.QueryAsync(new EmbedUsageQuery
        {
            GroupBy = EmbedUsageDimension.Origin,
            EventType = EmbedAnalyticsEventType.PolicyDenial
        }, CancellationToken.None);

        denials.Total.Should().Be(1);
        denials.Aggregates.Should().ContainSingle()
            .Which.Should().Be(new EmbedUsageAggregate { Key = "https://untrusted.example.com", Count = 1 });
        (await harness.ScalarAsync<short>($"SELECT deny_reason FROM {harness.Table("embed_analytics_events")}"))
            .Should().Be((short)EmbedPolicyDenyReason.OriginNotAllowed);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    public async Task Ingest_WithTheDatabaseUnreachable_ReturnsWithoutError()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.ExecuteAsync($"DROP TABLE {harness.Table("embed_analytics_events")}");
        var store = new PostgresEmbedAnalyticsStore(harness.Database);

        var ingest = () => store.IngestAsync(View(_start), CancellationToken.None);

        await ingest.Should().NotThrowAsync();
        store.HasQueuedEvents.Should().BeTrue();
        await store.Invoking(s => s.WriteQueuedAsync(CancellationToken.None)).Should().ThrowAsync<PostgresException>();
        store.HasQueuedEvents.Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    public async Task IngestBatch_BeyondQueueCapacity_DropsTheWholeBatchAndCountsIt()
    {
        await using var harness = await CreateHarnessAsync();
        var store = new PostgresEmbedAnalyticsStore(harness.Database);
        var fill = Enumerable.Range(0, PostgresEmbedAnalyticsStore.QueueCapacity)
            .Select(i => View(_start.AddSeconds(i)))
            .ToArray();
        await store.IngestBatchAsync(fill, CancellationToken.None);

        await store.IngestBatchAsync(fill[..2], CancellationToken.None);

        store.TakeDroppedCount().Should().Be(2);
        var written = 0;
        while (store.HasQueuedEvents)
        {
            written += await store.WriteQueuedAsync(CancellationToken.None);
        }

        written.Should().Be(PostgresEmbedAnalyticsStore.QueueCapacity);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/embed/usage")]
    public async Task DeleteExpired_RemovesOnlyEventsOlderThanRetention()
    {
        await using var harness = await CreateHarnessAsync();
        var store = new PostgresEmbedAnalyticsStore(harness.Database);
        var table = harness.Table("embed_analytics_events");
        TimeSpan[] ages = [PostgresEmbedAnalyticsStore.Retention + TimeSpan.FromDays(1), TimeSpan.FromDays(1)];
        foreach (var age in ages)
        {
            await harness.ExecuteAsync(
                $"INSERT INTO {table} (event_type, occurred_at) VALUES (0, statement_timestamp() - @age)",
                new NpgsqlParameter("age", NpgsqlDbType.Interval) { Value = age });
        }

        (await store.DeleteExpiredAsync(batchSize: 10, CancellationToken.None)).Should().Be(1);
        (await harness.ScalarAsync<long>($"SELECT count(*) FROM {table}")).Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    public async Task Writer_StoppedWithEventsQueued_DrainsThemToTheDatabase()
    {
        await using var harness = await CreateHarnessAsync();
        var store = new PostgresEmbedAnalyticsStore(harness.Database);
        using var writer = new EmbedAnalyticsWriter(store, NullLogger<EmbedAnalyticsWriter>.Instance);
        await writer.StartAsync(CancellationToken.None);

        await store.IngestBatchAsync([View(_start), View(_start.AddMinutes(1))], CancellationToken.None);
        await writer.StopAsync(CancellationToken.None);

        store.HasQueuedEvents.Should().BeFalse();
        (await harness.ScalarAsync<long>($"SELECT count(*) FROM {harness.Table("embed_analytics_events")}"))
            .Should().Be(2);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/embed/analytics")]
    public async Task WriteQueued_EventWithANonUtcOffset_IsStoredAtTheSameInstant()
    {
        await using var harness = await CreateHarnessAsync();
        var store = new PostgresEmbedAnalyticsStore(harness.Database);
        var hawaiiTime = _start.ToOffset(TimeSpan.FromHours(-10));

        await store.IngestAsync(View(hawaiiTime), CancellationToken.None);

        (await store.WriteQueuedAsync(CancellationToken.None)).Should().Be(1);
        (await harness.ScalarAsync<DateTime>($"SELECT occurred_at FROM {harness.Table("embed_analytics_events")}"))
            .Should().BeCloseTo(_start.UtcDateTime, TimeSpan.FromMilliseconds(1));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/embed/policy")]
    public async Task WriteQueued_TextWithANulCharacter_StoresTheBatchWithoutIt()
    {
        await using var harness = await CreateHarnessAsync();
        var store = new PostgresEmbedAnalyticsStore(harness.Database);

        await store.IngestBatchAsync(
            [View(_start), View(_start) with { ServiceId = "parcels\0west", LayerId = "\0" }],
            CancellationToken.None);

        (await store.WriteQueuedAsync(CancellationToken.None)).Should().Be(2);
        (await harness.ScalarAsync<long>(
            $"SELECT count(*) FROM {harness.Table("embed_analytics_events")} WHERE service_id = 'parcelswest'"))
            .Should().Be(1);
    }

    private static EmbedAnalyticsEvent View(DateTimeOffset occurredAt) => new()
    {
        EventType = EmbedAnalyticsEventType.View,
        KeyId = Guid.NewGuid(),
        IntegrationId = "portal-west",
        TenantId = "county-a",
        Origin = "https://maps.county-a.example",
        ServiceId = "parcels",
        LayerId = "0",
        OccurredAt = occurredAt
    };

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresEmbedAnalyticsStoreTests));
}
