// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Streaming;

public sealed partial class FeatureStreamEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task WebSocket_RouteRefreshFailsWhileAChangeIsRead_SendsEveryChange()
        => AssertInterruptedRefreshLosesNoChangeAsync(CancellationToken.None);

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public Task WebSocket_AnotherCallerLeavesDuringARouteRefresh_SendsEveryChange()
        => AssertInterruptedRefreshLosesNoChangeAsync(new CancellationToken(canceled: true));

    private static async Task AssertInterruptedRefreshLosesNoChangeAsync(CancellationToken refreshCaller)
    {
        var log = new FakeFeatureChangeEventStore();
        var store = new InterruptedRoutesChangeStore(log, refreshCaller);
        await using var fixture = CreateSweepFixture(store, sweepInterval: "00:00:00.050");
        await fixture.InitializeAsync();
        store.Routes = fixture.GetService<FeatureStreamRoutabilityGuard>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var socket = await ConnectAsync(fixture, "", timeout.Token);
        await SubscribeAsync(socket, """{"type":"subscribe","subscriptionId":"live","layerId":0}""", timeout.Token);

        var duringRefresh = log.Append(LayerChange(layerId: 0, objectId: 1));
        await store.Interrupted.WaitAsync(timeout.Token);
        var later = log.Append(LayerChange(layerId: 0, objectId: 2));

        var received = await ReadChangesUntilQuietAsync(socket, TimeSpan.FromSeconds(4));
        received.Select(CursorOf).Should().Equal(duringRefresh.Cursor, later.Cursor);
    }

    [UnitTest]
    public async Task Replay_WhileTheRoutesAreMissing_StaysBeforeTheChange()
    {
        var snapshot = await new TestMetadataV2GraphBuilder()
            .AddResource("roads", "Roads")
            .AddStorageBinding("roads-storage", "roads", "test.layers.roads", storageLayerId: 0)
            .AddService("test", "test")
            .AddPublication("roads-layer", "test", "roads", layerIndex: 0, storageBindingId: "roads-storage")
            .BuildProvider()
            .GetCurrentAsync();
        var routes = new FeatureStreamRoutabilityGuard();
        var replay = new FeatureStreamReplayHarness.Replay(
            new DefaultHttpContext().Response,
            FeatureStreamReplayHarness.CreateStoreWithOneChange(),
            new StreamSubscriptionFilter(layerIds: [0], routabilityGuard: routes));

        (await FeatureStreamReplayHarness.ReplayAsync(replay, CancellationToken.None)).Should().Be(0);
        routes.Update(routes.BeginRefresh(), snapshot);
        (await FeatureStreamReplayHarness.ReplayAsync(replay, CancellationToken.None)).Should().Be(1);
    }
}
