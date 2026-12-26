// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Events;

public sealed partial class FeatureChangeWebhookDispatcherTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenReceiverRefusesTheEndpointThenRecovers_DeliversEveryEventInOrder()
    {
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1), CreateEvent(2), CreateEvent(3)));
        stores.Cursors.Seed(CursorName, 0);
        var cursorsSeen = new ConcurrentQueue<long>();
        var refusalsLeft = 2;
        using var handler = new StatusHandler(_ =>
        {
            cursorsSeen.Enqueue(stores.Cursors.Read(CursorName) ?? -1);
            return Interlocked.Decrement(ref refusalsLeft) >= 0 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
        });
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);
        await WaitForConditionAsync(() => stores.Cursors.Read(CursorName) == 3L, TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(20));
        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);

        Assert.Equal(3L, stores.Cursors.Read(CursorName));
        Assert.Equal(["evt-1", "evt-1", "evt-1", "evt-2", "evt-3"], handler.SentEventIds);
        Assert.Equal([0L, 0L, 0L, 1L, 2L], cursorsSeen.ToArray());
        Assert.Empty(stores.Notices.Raised);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenReceiverRejectsAPayload_RaisesAnOpsNoticeNamingTheSkippedEvent()
    {
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1), CreateEvent(2)));
        stores.Cursors.Seed(CursorName, 0);
        using var handler = new StatusHandler(eventId => eventId == "evt-1" ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);
        await WaitForConditionAsync(() => stores.Cursors.Read(CursorName) == 2L, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);

        var notice = Assert.Single(stores.Notices.Raised);
        Assert.Equal("skipped:evt-1", notice.DedupeIdentifier);
        Assert.Equal("evt-1", notice.Attributes!["eventId"]);
        Assert.Equal("1", notice.Attributes["cursor"]);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenTheHeadStaysHeld_RaisesAHeldNoticeAndKeepsTheEvent()
    {
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1)));
        stores.Cursors.Seed(CursorName, 0);
        using var handler = new StatusHandler(_ => HttpStatusCode.Forbidden);
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));
        typeof(FeatureChangeWebhookDispatcher)
            .GetField("_consecutiveFailedPasses", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dispatcher, FeatureChangeWebhookDispatcher.HeldHeadNoticeAfterFailedPasses - 1);

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);
        await WaitForConditionAsync(() => stores.Notices.Raised.Length > 0, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);

        Assert.Equal(0L, stores.Cursors.Read(CursorName));
        Assert.All(stores.Notices.Raised, notice => Assert.Equal("held:evt-1", notice.DedupeIdentifier));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenDnsValidationFailsRepeatedly_BacksOffAndRaisesHeldNotice()
    {
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1)));
        stores.Cursors.Seed(CursorName, 0);
        using var handler = new StatusHandler(_ => HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));
        var urlValidator = typeof(FeatureChangeWebhookDispatcher)
            .GetProperty("UrlValidator", BindingFlags.Instance | BindingFlags.NonPublic)!;
        urlValidator.SetValue(
            dispatcher,
            (Func<string, CancellationToken, Task<FeatureChangeWebhookUrlValidationResult>>)((_, _) =>
                Task.FromResult(FeatureChangeWebhookUrlValidationResult.Failure(
                    FeatureChangeWebhookUrlValidation.DisallowedAddressMessage))));
        typeof(FeatureChangeWebhookDispatcher)
            .GetField("_consecutiveFailedPasses", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dispatcher, FeatureChangeWebhookDispatcher.HeldHeadNoticeAfterFailedPasses - 1);

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);
        await WaitForConditionAsync(() => stores.Notices.Raised.Length > 0, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);

        var notice = Assert.Single(stores.Notices.Raised);
        Assert.Equal("held:url-validation", notice.DedupeIdentifier);
        var failedPasses = (int)typeof(FeatureChangeWebhookDispatcher)
            .GetField("_consecutiveFailedPasses", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(dispatcher)!;
        Assert.True(failedPasses >= FeatureChangeWebhookDispatcher.HeldHeadNoticeAfterFailedPasses);
        Assert.True(FeatureChangeWebhookDispatcher.ComputeFailedPassDelay(failedPasses) > TimeSpan.FromSeconds(1));
        Assert.Empty(handler.SentEventIds);
    }

    private sealed class RecordingOpsNoticeSink : IOpsNoticeSink
    {
        private readonly ConcurrentQueue<OpsNotice> _raised = new();

        public OpsNotice[] Raised => _raised.ToArray();

        public Task RaiseAsync(OpsNotice notice, CancellationToken cancellationToken = default)
        {
            _raised.Enqueue(notice);
            return Task.CompletedTask;
        }
    }
}
