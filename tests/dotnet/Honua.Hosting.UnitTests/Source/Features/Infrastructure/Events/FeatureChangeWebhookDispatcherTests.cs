// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Events;

[Protocol(TestProtocols.TestQuality)]
public sealed partial class FeatureChangeWebhookDispatcherTests
{
    private const string PublicIpLiteralWebhookUrl = "https://1.1.1.1/feature-change";
    private const string CursorName = FeatureChangeWebhookDispatcher.StreamName;

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task FeatureChangeWebhookUrlValidation_RejectsPrivateAddressTargets()
    {
        var result = await FeatureChangeWebhookUrlValidation.ValidateAsync(
            "https://hooks.example.com/feature-change",
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }));

        Assert.False(result.IsValid);
        Assert.Equal(FeatureChangeWebhookUrlValidation.DisallowedAddressMessage, result.ErrorMessage);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task DeliverWithRetryAsync_WhenWebhookUrlIsUnsafe_DoesNotSendRequest()
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        using var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        httpClientFactory.CreateClient("feature-change-webhook").Returns(httpClient);

        using var dispatcher = CreateDispatcher(new DispatcherStores(), httpClientFactory, "https://localhost/webhook");

        await InvokeDeliverWithRetryAsync(dispatcher, CreateEvent(1), CancellationToken.None);

        httpClientFactory.DidNotReceive().CreateClient("feature-change-webhook");
        Assert.Equal(0, handler.SendCount);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void FeatureChangeWebhookOptionsValidator_WhenEnabledWithUnsafeUrl_FailsValidation()
    {
        var validator = new FeatureChangeWebhookOptionsValidator();

        var result = validator.Validate(
            name: null,
            new FeatureChangeWebhookOptions
            {
                Enabled = true,
                Url = "https://localhost/webhook",
                Secret = "secret",
                MaxAttempts = 1,
                RequestTimeoutSeconds = 5
            });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures, failure => failure.Contains("unsafe", StringComparison.OrdinalIgnoreCase) ||
                                                   failure.Contains("private", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AddValidatedHeader_WithControlCharacters_SanitizesHeaderValue()
    {
        using var request = new HttpRequestMessage();

        WebhookDeliveryHelper.AddValidatedHeader(request.Headers, "X-Honua-Event-Id", "evt-\r\n1");

        Assert.Equal("evt-1", Assert.Single(request.Headers.GetValues("X-Honua-Event-Id")));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void CreatePinnedDnsHttpMessageHandler_UsesSocketsHandlerWithPinnedConnectCallback()
    {
        using var handler = Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            WebhookDeliveryHelper.PinnedDnsOptions);

        var socketsHandler = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(socketsHandler.AllowAutoRedirect);
        Assert.NotNull(socketsHandler.ConnectCallback);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_OnFirstStart_InitialisesCursorToHeadAndDeliversNothingOlder()
    {
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1), CreateEvent(3)));
        using var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);

        await WaitForConditionAsync(
            () => stores.Events.QueriedCursors.Contains(3L),
            TimeSpan.FromSeconds(3),
            TimeSpan.FromMilliseconds(20));

        Assert.Equal(3L, stores.Cursors.Read(CursorName));
        Assert.DoesNotContain(0L, stores.Events.QueriedCursors);
        Assert.Equal(0, handler.SendCount);

        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenEventsAreDelivered_AdvancesStoredCursor()
    {
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(2), CreateEvent(5), CreateEvent(9)));
        stores.Cursors.Seed(CursorName, 2);
        using var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);

        await WaitForConditionAsync(
            () => stores.Cursors.Read(CursorName) == 9L,
            TimeSpan.FromSeconds(3),
            TimeSpan.FromMilliseconds(20));

        Assert.Equal(9L, stores.Cursors.Read(CursorName));
        Assert.Equal(2, handler.SendCount);

        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenAnotherOwnerHoldsLease_DeliversNothing()
    {
        var leases = new InMemoryLeaseStore();
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1)), leases);
        stores.Cursors.Seed(CursorName, 0);
        leases.HoldForOtherOwner(CursorName);
        using var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);

        await WaitForConditionAsync(
            () => leases.AcquireAttempts >= 2,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(20));

        Assert.True(leases.AcquireAttempts >= 2);
        Assert.Empty(stores.Events.QueriedCursors);
        Assert.Equal(0, handler.SendCount);
        Assert.Equal(0L, stores.Cursors.Read(CursorName));

        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenLeaseIsLostDuringDelivery_CancelsInFlightWebhookRequest()
    {
        var leases = new InMemoryLeaseStore();
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1)), leases);
        stores.Cursors.Seed(CursorName, 0);
        using var handler = new CancellationAwareHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);

        await handler.WaitForRequestAsync().WaitAsync(TimeSpan.FromSeconds(3));
        leases.HoldForOtherOwner(CursorName);

        await handler.WaitForCancellationAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0L, stores.Cursors.Read(CursorName));

        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenOneLeaseRenewalFails_RecoversAndDeliversLaterEvents()
    {
        var leases = new InMemoryLeaseStore();
        var events = new ListFeatureChangeEventStore(CreateEvent(1));
        var stores = new DispatcherStores(events, leases);
        stores.Cursors.Seed(CursorName, 0);
        using var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);

        await WaitForConditionAsync(() => stores.Cursors.Read(CursorName) == 1L, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
        leases.FailNextRenewal();
        events.Append(CreateEvent(2));

        await WaitForConditionAsync(() => stores.Cursors.Read(CursorName) == 2L, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));

        Assert.Equal(2L, stores.Cursors.Read(CursorName));
        Assert.Equal(2, handler.SendCount);

        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenReceiverRejectsAnEvent_SkipsAndLogsItAndDeliversLaterEvents()
    {
        var logger = Substitute.For<ILogger<FeatureChangeWebhookDispatcher>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1), CreateEvent(2), CreateEvent(3))) { Logger = logger };
        stores.Cursors.Seed(CursorName, 0);
        using var handler = new StatusHandler(eventId => eventId == "evt-1" ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);
        await WaitForConditionAsync(() => stores.Cursors.Read(CursorName) == 3L, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);

        Assert.Equal(3L, stores.Cursors.Read(CursorName));
        Assert.Equal(["evt-1", "evt-2", "evt-3"], handler.SentEventIds);
        var entries = LoggedEntries(logger);
        Assert.Contains(entries, entry => entry.EventId == 9109 && entry.Message.Contains("evt-1", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.EventId == 9002 && entry.Message.Contains("event evt-1 ", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_WhenReceiverKeepsFailing_KeepsTheEventAndBacksOffBetweenPasses()
    {
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(CreateEvent(1)));
        stores.Cursors.Seed(CursorName, 0);
        using var handler = new StatusHandler(_ => HttpStatusCode.ServiceUnavailable);
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));

        using var cts = new CancellationTokenSource();
        var executeTask = InvokeExecuteAsync(dispatcher, cts.Token);
        // Passes at about 0, 1, 3 and 7 s; a fixed one-second poll would send six or seven times.
        await Task.Delay(TimeSpan.FromSeconds(6.5));
        await CancelAndAwaitDispatcherShutdownAsync(cts, executeTask);

        Assert.Equal(0L, stores.Cursors.Read(CursorName));
        Assert.InRange(handler.SentEventIds.Length, 1, 4);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task TryHoldLease_WhenAnotherNodeHoldsTheLease_ClearsFailedPassBackoff()
    {
        var leases = new InMemoryLeaseStore();
        leases.HoldForOtherOwner(CursorName);
        var stores = new DispatcherStores(new ListFeatureChangeEventStore(), leases);
        using var handler = new CountingHandler();
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var dispatcher = CreateDispatcher(stores, CreateHttpClientFactory(httpClient));
        var failedPasses = typeof(FeatureChangeWebhookDispatcher).GetField(
            "_consecutiveFailedPasses",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(failedPasses);
        failedPasses!.SetValue(dispatcher, 8);

        var method = typeof(FeatureChangeWebhookDispatcher).GetMethod(
            "TryHoldLeaseAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var held = method!.Invoke(dispatcher, new object[] { CancellationToken.None }) as Task<bool>;
        Assert.NotNull(held);

        Assert.False(await held!);
        Assert.Equal(0, failedPasses.GetValue(dispatcher));
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(9, 256)]
    [InlineData(10, 300)]
    [InlineData(int.MaxValue, 300)]
    public void ComputeFailedPassDelay_DoublesPerFailedPassUpToFiveMinutes(int failedPasses, int expectedSeconds)
        => Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), FeatureChangeWebhookDispatcher.ComputeFailedPassDelay(failedPasses));

    private static FeatureChangeWebhookDispatcher CreateDispatcher(
        DispatcherStores stores,
        IHttpClientFactory httpClientFactory,
        string url = PublicIpLiteralWebhookUrl)
        => new(
            stores.Events,
            stores.Cursors,
            stores.Leases,
            httpClientFactory,
            Options.Create(new FeatureChangeWebhookOptions
            {
                Enabled = true,
                Url = url,
                Secret = "super-secret",
                MaxAttempts = 1,
                RequestTimeoutSeconds = 30
            }),
            stores.Logger)
        {
            Notices = stores.Notices
        };

    private static IHttpClientFactory CreateHttpClientFactory(HttpClient httpClient)
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("feature-change-webhook").Returns(httpClient);
        return httpClientFactory;
    }

    private static FeatureChangeEvent CreateEvent(long cursor)
        => new()
        {
            EventId = $"evt-{cursor}",
            Cursor = cursor,
            Timestamp = DateTimeOffset.UtcNow,
            ServiceId = "svc",
            LayerId = 42,
            ObjectId = 99,
            Operation = "update",
            Protocol = "FeatureServer",
            RequestId = "req-1"
        };

    private static async Task InvokeDeliverWithRetryAsync(
        FeatureChangeWebhookDispatcher dispatcher,
        FeatureChangeEvent featureEvent,
        CancellationToken cancellationToken)
    {
        var method = typeof(FeatureChangeWebhookDispatcher).GetMethod(
            "DeliverWithRetryAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(method);

        var task = method!.Invoke(
            dispatcher,
            new object[] { featureEvent, new Uri("https://localhost/webhook"), cancellationToken }) as Task<WebhookDeliveryOutcome>;
        Assert.NotNull(task);
        await task!;
    }

    private static async Task InvokeExecuteAsync(
        FeatureChangeWebhookDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        var method = typeof(FeatureChangeWebhookDispatcher).GetMethod(
            "ExecuteAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(method);

        var task = method!.Invoke(
            dispatcher,
            new object[] { cancellationToken }) as Task;
        Assert.NotNull(task);
        await task!;
    }

    private static async Task WaitForConditionAsync(
        Func<bool> condition,
        TimeSpan timeout,
        TimeSpan pollInterval)
    {
        var start = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - start >= timeout)
            {
                break;
            }

            await Task.Delay(pollInterval);
        }
    }

    private static async Task CancelAndAwaitDispatcherShutdownAsync(
        CancellationTokenSource cancellationTokenSource,
        Task executeTask)
    {
        cancellationTokenSource.Cancel();
        try
        {
            await executeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
        {
            // ExecuteAsync either observes cancellation at an await or exits at the loop guard.
        }
    }

    private sealed record DispatcherStores(ListFeatureChangeEventStore Events, InMemoryLeaseStore? Leases = null)
    {
        public DispatcherStores()
            : this(new ListFeatureChangeEventStore())
        {
        }

        public InMemoryStreamCursorStore Cursors { get; } = new();

        public ILogger<FeatureChangeWebhookDispatcher> Logger { get; init; } = NullLogger<FeatureChangeWebhookDispatcher>.Instance;

        public RecordingOpsNoticeSink Notices { get; } = new();
    }

    // LoggerMessage state formats to the rendered message.
    private static (int EventId, string Message)[] LoggedEntries(ILogger logger)
        => logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments())
            .Select(arguments => (((EventId)arguments[1]!).Id, arguments[2]?.ToString() ?? string.Empty))
            .ToArray();

    private sealed class CountingHandler : HttpMessageHandler
    {
        private int _sendCount;

        public int SendCount => Volatile.Read(ref _sendCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            // Ownership transfers to the HttpClient pipeline/caller, which disposes it; not this handler's responsibility.
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class StatusHandler(Func<string, HttpStatusCode> statusForEvent) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _sentEventIds = new();

        public string[] SentEventIds => _sentEventIds.ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var eventId = request.Headers.GetValues("X-Honua-Event-Id").Single();
            _sentEventIds.Enqueue(eventId);
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(statusForEvent(eventId)));
        }
    }

    private sealed class CancellationAwareHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _requestCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitForRequestAsync() => _requestStarted.Task;

        public Task WaitForCancellationAsync() => _requestCancelled.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requestStarted.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            catch (OperationCanceledException)
            {
                _requestCancelled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class ListFeatureChangeEventStore(params FeatureChangeEvent[] events) : IFeatureChangeEventStore
    {
        private readonly ConcurrentQueue<FeatureChangeEvent> _events = new(events);
        private readonly ConcurrentQueue<long> _queriedCursors = new();

        public IReadOnlyCollection<long> QueriedCursors => _queriedCursors.ToArray();

        public void Append(FeatureChangeEvent featureEvent) => _events.Enqueue(featureEvent);

        public Task<long> GetCurrentCursorAsync(CancellationToken cancellationToken = default)
        {
            var snapshot = _events.ToArray();
            return Task.FromResult(snapshot.Length == 0 ? 0L : snapshot.Max(static featureEvent => featureEvent.Cursor));
        }

        public Task<IReadOnlyList<FeatureChangeEvent>> QueryAsync(
            FeatureChangeEventQuery query,
            CancellationToken cancellationToken = default)
        {
            var after = query.Cursor ?? 0;
            _queriedCursors.Enqueue(after);
            return Task.FromResult<IReadOnlyList<FeatureChangeEvent>>(
                _events.Where(featureEvent => featureEvent.Cursor > after)
                    .OrderBy(static featureEvent => featureEvent.Cursor)
                    .Take(query.Limit)
                    .ToArray());
        }
    }

    private sealed class InMemoryStreamCursorStore : IStreamCursorStore
    {
        private readonly ConcurrentDictionary<string, long> _positions = new(StringComparer.Ordinal);

        public long? Read(string name) => _positions.TryGetValue(name, out var position) ? position : null;

        public void Seed(string name, long position) => _positions[name] = position;

        public Task<long?> ReadAsync(string name, CancellationToken ct) => Task.FromResult(Read(name));

        public Task WriteAsync(string name, long position, CancellationToken ct)
        {
            _positions.AddOrUpdate(name, position, (_, stored) => Math.Max(stored, position));
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryLeaseStore : ILeaseStore
    {
        private readonly ConcurrentDictionary<string, string> _owners = new(StringComparer.Ordinal);
        private int _acquireAttempts;
        private int _failNextRenewal;

        public int AcquireAttempts => Volatile.Read(ref _acquireAttempts);

        public void HoldForOtherOwner(string leaseKey) => _owners[leaseKey] = "other-owner";

        public void FailNextRenewal() => Interlocked.Exchange(ref _failNextRenewal, 1);

        public Task<bool> TryAcquireAsync(LeaseClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _acquireAttempts);
            return Task.FromResult(_owners.TryAdd(claim.LeaseKey, claim.OwnerId));
        }

        public Task<bool> RenewAsync(LeaseClaim claim, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failNextRenewal, 0) == 1)
            {
                throw new IOException("Transient lease renewal failure.");
            }

            return Task.FromResult(_owners.TryGetValue(claim.LeaseKey, out var owner) && owner == claim.OwnerId);
        }

        public Task ReleaseAsync(LeaseClaim claim, CancellationToken cancellationToken = default)
        {
            _owners.TryRemove(new KeyValuePair<string, string>(claim.LeaseKey, claim.OwnerId));
            return Task.CompletedTask;
        }
    }
}
