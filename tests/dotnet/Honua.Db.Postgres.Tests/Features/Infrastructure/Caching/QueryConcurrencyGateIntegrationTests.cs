// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Configuration;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure.Caching;

[Collection("Database")]
[Protocol(ProtocolNames.TestQuality)]
public sealed class QueryConcurrencyGateIntegrationTests(PostgresFixture fixture)
{
    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpenConnectionAsync_ImmediateAndQueuedLeases_RecordsOnlyTimeSpentInQueue()
    {
        using var gate = new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 1,
            AdaptiveConcurrencyEnabled = false
        }, new AdvancingClock());
        using var provider = new CachingDatabaseConnectionProvider(
            fixture.DataSource,
            NullLogger<CachingDatabaseConnectionProvider>.Instance,
            concurrencyGate: gate);

        Task<DbConnection> queued;
        await using (await provider.OpenConnectionAsync())
        {
            gate.GetPressure().QueueWaitEwmaMs.Should().Be(0);
            queued = provider.OpenConnectionAsync();
            gate.GetSnapshot().QueuedWaiters.Should().Be(1);
        }

        await using (await queued)
        {
            gate.GetPressure().QueueWaitEwmaMs.Should().Be(20, "the 100 ms wait has a weight of 0.2");
        }

        await using (await provider.OpenConnectionAsync())
        {
            gate.GetPressure().QueueWaitEwmaMs.Should().Be(16, "the next immediate lease contributes zero");
        }

        gate.AvailableSlots.Should().Be(1);
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Interlocked.Add(ref _timestamp, 100);
    }
}
