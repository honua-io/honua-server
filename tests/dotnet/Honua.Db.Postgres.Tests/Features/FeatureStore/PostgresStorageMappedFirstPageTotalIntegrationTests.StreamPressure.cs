// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Transactions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    public enum StreamScenario
    {
        Saturated,
        NoWaiters,
        IdleSlot,
        OptedOut,
        OverLimit
    }

    [IntegrationTheory]
    [InlineData(StreamScenario.Saturated, "force_custom_plan 0 off")]
    [InlineData(StreamScenario.NoWaiters, "force_custom_plan 2 on")]
    [InlineData(StreamScenario.IdleSlot, "force_custom_plan 2 on")]
    [InlineData(StreamScenario.OptedOut, "force_custom_plan 2 on")]
    [InlineData(StreamScenario.OverLimit, "auto 2 on")]
    public async Task StreamFeaturesAsync_QueuedOrderedViewport_ScopesSerialPlanToSaturatedBoundedReads(
        StreamScenario scenario, string settings)
    {
        var (waiters, inFlight, limit, mode) = scenario switch
        {
            StreamScenario.Saturated => (1, 6, 1001, Reads.OnePass),
            StreamScenario.NoWaiters => (0, 6, 1001, Reads.OnePass),
            StreamScenario.IdleSlot => (1, 5, 1001, Reads.OnePass),
            StreamScenario.OptedOut => (1, 6, 1001, Reads.PageThenCount),
            StreamScenario.OverLimit => (1, 6, 1002, Reads.OnePass),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        SetAdmissionPressure(waiters, inFlight);
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", mode);
        var backend = await ReadBackendSettingsAsync();
        var query = OrderedViewport(49, 2) with { Limit = limit };
        await using (var rows = reader.StreamFeaturesAsync(1, query).GetAsyncEnumerator())
        {
            (await rows.MoveNextAsync()).Should().BeTrue();
            rows.Current.Id.Should().Be(1);
            rows.Current.Attributes["name"].Should().Be(settings);
        }

        (await ReadBackendSettingsAsync()).Should().Be(backend);
    }

    [IntegrationTest]
    public async Task StreamFeaturesAsync_QueuedOrderedViewport_LeavesTransactionSettingsIntact()
    {
        SetAdmissionPressure(1);
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        var reader = CreateReader("shapes", Reads.OnePass);
        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using (var rows = reader.StreamFeaturesAsync(1, OrderedViewport(49, 2)).GetAsyncEnumerator())
            {
                (await rows.MoveNextAsync()).Should().BeTrue();
                rows.Current.Attributes["name"].Should().Be("auto 2 on");
            }

            scope.Complete();
        }

        await AssertSessionRestoredAsync();
    }
}
