// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Realtime;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpStreamingTests
{
    private static readonly ClaimsPrincipal Principal =
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-user")], "Test"));

    [UnitTest]
    public void Session_EnqueueAndRead_DeliversFramesInOrder()
    {
        var sessions = new McpSessionManager();
        var id = sessions.CreateSession();

        sessions.TryEnqueue(id, "frame-1").Should().BeTrue();
        sessions.TryEnqueue(id, "frame-2").Should().BeTrue();
        sessions.TryEnqueue("never-issued", "x").Should().BeFalse();

        sessions.TryGetReader(id, out var reader).Should().BeTrue();
        reader.TryRead(out var first).Should().BeTrue();
        reader.TryRead(out var second).Should().BeTrue();
        first.Should().Be("frame-1");
        second.Should().Be("frame-2");
    }

    [UnitTest]
    public void Session_AssociateJob_RoutesJobToOwningSession()
    {
        var sessions = new McpSessionManager();
        var id = sessions.CreateSession();
        sessions.AssociateJob(id, "job-7");

        sessions.TryGetJobSession("job-7", out var resolved).Should().BeTrue();
        resolved.Should().Be(id);
        sessions.TryGetJobSession("unknown-job", out _).Should().BeFalse();
    }

    [UnitTest]
    public void Session_Terminate_CompletesChannelAndCancelsLifetime()
    {
        var sessions = new McpSessionManager();
        var id = sessions.CreateSession();
        sessions.TryGetReader(id, out var reader).Should().BeTrue();
        var token = sessions.GetLifetimeToken(id);

        sessions.Terminate(id).Should().BeTrue();

        token.IsCancellationRequested.Should().BeTrue("terminating a session cancels its lifetime token");
        reader.Completion.IsCompleted.Should().BeTrue("terminating a session completes its notification channel");
        sessions.TryGetReader(id, out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task Publisher_PublishMessage_AppendsWellFormedJsonRpcNotification()
    {
        await using var sessions = new McpSessionManager();
        var id = sessions.CreateSession();
        var publisher = CreatePublisher(sessions, out var drafts);
        using var data = JsonDocument.Parse("""{"jobId":"job-9"}""");

        (await publisher.PublishMessage(id, "info", "honua.jobs", data.RootElement)).Should().BeTrue();

        var draft = drafts.Should().ContainSingle().Subject;
        draft.ScopeKey.Should().Be(id);
        var root = draft.Payload;
        root.GetProperty("jsonrpc").GetString().Should().Be("2.0");
        root.GetProperty("method").GetString().Should().Be("notifications/message");
        var parameters = root.GetProperty("params");
        parameters.GetProperty("level").GetString().Should().Be("info");
        parameters.GetProperty("logger").GetString().Should().Be("honua.jobs");
        parameters.GetProperty("data").GetProperty("jobId").GetString().Should().Be("job-9");
        parameters.TryGetProperty("progressToken", out _).Should().BeFalse("job status carries no invented progress token");
    }

    [UnitTest]
    public async Task Publisher_Broadcast_AppendsOneSharedNotification()
    {
        await using var sessions = new McpSessionManager();
        var first = sessions.CreateSession();
        var second = sessions.CreateSession();
        var publisher = CreatePublisher(sessions, out var drafts);

        (await publisher.BroadcastResourcesListChanged()).Should().Be(2);
        var draft = drafts.Should().ContainSingle().Subject;
        draft.ScopeKey.Should().Be("*");
        draft.Payload.GetProperty("method").GetString().Should().Be("notifications/resources/list_changed");
    }

    [UnitTest]
    public async Task Publisher_ConfiguredProviderFailure_DoesNotFallBackToLocalDelivery()
    {
        await using var sessions = new McpSessionManager();
        var sessionId = sessions.CreateSession();
        sessions.TryGetReader(sessionId, out var reader).Should().BeTrue();
        var provider = new RecordingFanoutProvider([], failAppend: true);
        var publisher = new McpNotificationPublisher(sessions, NullLogger<McpNotificationPublisher>.Instance, provider);

        using var data = JsonDocument.Parse("{}");
        var payload = data.RootElement.Clone();
        Func<Task> progress = () => publisher.PublishMessage(sessionId, "info", "honua.jobs", payload).AsTask();
        Func<Task> broadcast = () => publisher.BroadcastResourcesListChanged().AsTask();
        await progress.Should().ThrowAsync<IOException>();
        await broadcast.Should().ThrowAsync<IOException>();
        reader.TryRead(out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task ProgressBridge_PumpsCanonicalJobProgress_ToOwningSessionUntilTerminal()
    {
        var sessions = new McpSessionManager();
        var id = sessions.CreateSession();
        sessions.AssociateJob(id, "job-1");

        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-1", Principal, Arg.Any<CancellationToken>())
            .Returns(
                JobRecord(ExecutionJobStatus.Running, 10, "Provisioning"),
                JobRecord(ExecutionJobStatus.Running, 60, "Executing"),
                JobRecord(ExecutionJobStatus.Succeeded, 100, "Complete"));

        var publisher = CreatePublisher(sessions, out var drafts);
        var bridge = new McpJobProgressBridge(
            publisher,
            sessions,
            Substitute.For<IServiceScopeFactory>(),
            NullLogger<McpJobProgressBridge>.Instance);

        await bridge.PumpAsync(id, "job-1", Principal, jobService, TimeSpan.Zero, CancellationToken.None);

        var progresses = new List<double>();
        foreach (var draft in drafts)
        {
            draft.ScopeKey.Should().Be(id);
            var root = draft.Payload;
            root.GetProperty("method").GetString().Should().Be("notifications/message", "no invented progress token");
            var data = root.GetProperty("params").GetProperty("data");
            data.GetProperty("jobId").GetString().Should().Be("job-1");
            data.GetProperty("uri").GetString().Should().Be("honua://jobs/job-1");
            progresses.Add(data.GetProperty("progress").GetDouble());
        }

        var expectedProgress = new[] { 10d, 60d, 100d };
        progresses.Should().Equal(expectedProgress,
            "the bridge emits a frame on each observed progress change and a final terminal frame");
        await jobService.Received(3).GetJobAsync("job-1", Principal, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ProgressBridge_SessionLevelAboveInfo_SuppressesJobStatusMessages()
    {
        await using var sessions = new McpSessionManager();
        var id = sessions.CreateSession();
        (await sessions.SetLogLevelAsync(id, "warning", CancellationToken.None)).Should().BeTrue();
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-1", Principal, Arg.Any<CancellationToken>())
            .Returns(JobRecord(ExecutionJobStatus.Succeeded, 100, "Complete"));
        var publisher = CreatePublisher(sessions, out var drafts);
        var bridge = new McpJobProgressBridge(
            publisher, sessions, Substitute.For<IServiceScopeFactory>(), NullLogger<McpJobProgressBridge>.Instance);

        await bridge.PumpAsync(id, "job-1", Principal, jobService, TimeSpan.Zero, CancellationToken.None);

        drafts.Should().BeEmpty("job status is info, below the session's logging/setLevel choice");
    }

    [UnitTest]
    public async Task ProgressBridge_FailedJob_ReachesASessionThatAskedForErrorsOnly()
    {
        await using var sessions = new McpSessionManager();
        var id = sessions.CreateSession();
        (await sessions.SetLogLevelAsync(id, "error", CancellationToken.None)).Should().BeTrue();
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-1", Principal, Arg.Any<CancellationToken>())
            .Returns(JobRecord(ExecutionJobStatus.Failed, 40, "Executing"));
        var publisher = CreatePublisher(sessions, out var drafts);
        var bridge = new McpJobProgressBridge(
            publisher, sessions, Substitute.For<IServiceScopeFactory>(), NullLogger<McpJobProgressBridge>.Instance);

        await bridge.PumpAsync(id, "job-1", Principal, jobService, TimeSpan.Zero, CancellationToken.None);

        var parameters = drafts.Should().ContainSingle().Subject.Payload.GetProperty("params");
        parameters.GetProperty("level").GetString().Should().Be("error");
        parameters.GetProperty("data").GetProperty("status").GetString().Should().Be(nameof(ExecutionJobStatus.Failed));
    }

    [UnitTest]
    public async Task GetStream_WithoutProvider_DeliversLocalNotificationAndPreservesSession()
    {
        await using var sessions = new McpSessionManager();
        var sessionId = sessions.CreateSession();
        sessions.TryEnqueue(sessionId, "local-notification").Should().BeTrue();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(sessions);
        services.AddSingleton(Options.Create(new McpOptions { ServerInitiatedStreamEnabled = true }));
        await using var provider = services.BuildServiceProvider();
        using var output = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Headers.Accept = "text/event-stream";
        context.Request.Headers[McpSessionManager.SessionHeaderName] = sessionId;
        context.Response.Body = output;

        var streaming = McpEndpointExtensions.HandleGetAsync(context, cancellation.Token);
        cancellation.Cancel();
        await streaming;

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        Encoding.UTF8.GetString(output.ToArray()).Should().Contain("data: local-notification");
        sessions.TryGetReader(sessionId, out _).Should().BeTrue();
    }

    [UnitTest]
    public async Task GetStream_WhenOwnershipUnavailable_RejectsBeforeSubscribing()
    {
        var fanout = new RecordingFanoutProvider([]);
        var (sessions, sessionId, services, context) = CreateStreamContext(fanout);
        await using var scope = services;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await McpEndpointExtensions.HandleGetAsync(context, timeout.Token);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        fanout.Subscriptions.Should().Be(0);
        sessions.TryGetReader(sessionId, out _).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetStream_WhenDisconnectedOrOwnershipLost_ReleasesLeaseAndPreservesSession(bool loseOwnership)
    {
        using var lease = new TestStreamLease();
        var fanout = new RecordingFanoutProvider([]) { StreamLease = lease };
        var (sessions, sessionId, services, context) = CreateStreamContext(fanout);
        await using var scope = services;
        using var cancellation = new CancellationTokenSource();
        var streaming = McpEndpointExtensions.HandleGetAsync(context, cancellation.Token);
        fanout.Subscriptions.Should().Be(1);
        if (loseOwnership)
        {
            lease.Lose();
        }
        else
        {
            cancellation.Cancel();
        }

        await streaming.WaitAsync(TimeSpan.FromSeconds(5));

        lease.Released.Should().BeTrue();
        sessions.TryGetReader(sessionId, out _).Should().BeTrue();
    }

    [UnitTest]
    public async Task GetStream_WhenOwnershipExpired_DoesNotDeliverQueuedFrame()
    {
        using var lease = new TestStreamLease { SuccessfulChecks = 1 };
        var fanout = new RecordingFanoutProvider([]) { StreamLease = lease };
        var (sessions, sessionId, services, context) = CreateStreamContext(fanout);
        await using var scope = services;
        sessions.TryEnqueue(sessionId, "must-not-deliver").Should().BeTrue();
        using var output = new MemoryStream();
        context.Response.Body = output;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await McpEndpointExtensions.HandleGetAsync(context, timeout.Token);

        Encoding.UTF8.GetString(output.ToArray()).Should().NotContain("must-not-deliver");
        lease.Released.Should().BeTrue();
    }

    private static (McpSessionManager Sessions, string SessionId, ServiceProvider Services, DefaultHttpContext Context)
        CreateStreamContext(IRealtimeFanoutProvider fanout)
    {
        var sessions = new McpSessionManager();
        var sessionId = sessions.CreateSession();
        var services = new ServiceCollection().AddLogging().AddSingleton(sessions)
            .AddSingleton(fanout)
            .AddSingleton(Options.Create(new McpOptions { ServerInitiatedStreamEnabled = true }))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Headers.Accept = "text/event-stream";
        context.Request.Headers[McpSessionManager.SessionHeaderName] = sessionId;
        return (sessions, sessionId, services, context);
    }

    private sealed class TestStreamLease : IRealtimeStreamLease, IDisposable
    {
        private readonly CancellationTokenSource _lost = new();
        public bool Held { get; set; } = true;
        public int SuccessfulChecks { get; set; } = int.MaxValue;
        public bool IsHeld => Held && SuccessfulChecks-- > 0;
        public CancellationToken LostToken => _lost.Token;
        public bool Released { get; private set; }
        public void Lose()
        {
            Held = false;
            _lost.Cancel();
        }
        public ValueTask DisposeAsync()
        {
            Released = true;
            return ValueTask.CompletedTask;
        }
        public void Dispose() => _lost.Dispose();
    }

    [UnitTest]
    public async Task PumpSessionStream_WritesQueuedFramesAsSseMessageEvents()
    {
        var channel = Channel.CreateUnbounded<string>();
        channel.Writer.TryWrite("""{"method":"notifications/resources/list_changed"}""");
        channel.Writer.Complete();

        using var output = new MemoryStream();
        await McpEndpointExtensions.PumpSessionStreamAsync(output, channel.Reader, CancellationToken.None);

        var text = Encoding.UTF8.GetString(output.ToArray());
        text.Should().Contain("event: message\n");
        text.Should().Contain("""data: {"method":"notifications/resources/list_changed"}""");
        text.Should().EndWith("\n\n", "each SSE event is terminated by a blank line");
    }

    [UnitTest]
    public void NotificationModels_AreResolvableFromSourceGeneratedContext()
    {
        // AOT guard: the new wire types must be source-generated, not reflection
        // fallback, since the MCP path serializes them with the slice context.
        McpJsonContext.Default.McpJsonRpcNotification.Should().NotBeNull();
        McpJsonContext.Default.McpLogMessageParams.Should().NotBeNull();
        McpJsonContext.Default.McpSetLevelParams.Should().NotBeNull();
    }

    private static ExecutionJobRecord JobRecord(ExecutionJobStatus status, double percent, string phase) => new()
    {
        OperationId = "job-1",
        Status = status,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        PercentComplete = percent,
        CurrentPhase = phase,
        Spec = new ExecutionJobSpec
        {
            TargetKind = default,
            Backend = "test",
            Kind = default,
            WorkloadName = "workload"
        }
    };
    private static McpNotificationPublisher CreatePublisher(McpSessionManager sessions, out List<RealtimeEventDraft> drafts)
    {
        var recorded = new List<RealtimeEventDraft>();
        drafts = recorded;
        var provider = new RecordingFanoutProvider(recorded);
        return new McpNotificationPublisher(sessions, NullLogger<McpNotificationPublisher>.Instance, provider);
    }

    [UnitTest]
    public async Task RealtimeReset_CarriesResumableHeadId_SoReconnectDoesNotResetAgain()
    {
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        provider.Subscribe(Arg.Do<RealtimeSubscriptionRequest>(request =>
        {
            request.Writer.TryWrite(new RealtimeDelivery.Reset("retention", 42));
        })).Returns(Substitute.For<IRealtimeSubscription>());
        var lease = Substitute.For<IRealtimeStreamLease>();
        lease.IsHeld.Returns(true);
        var local = Channel.CreateUnbounded<string>();
        using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await using (var subscription = new RealtimeStreamSubscription(provider, "session-a", 7, lease))
        {
            await McpRealtimeStream.PumpAsync(output, local.Reader, subscription, timeout.Token);
        }

        var frames = Encoding.UTF8.GetString(output.ToArray());
        frames.Should().Contain("id: mcp:42\nevent: reset\n");
        var lastEventId = frames.Split('\n').Last(line => line.StartsWith("id: ", StringComparison.Ordinal))["id: ".Length..];
        McpRealtimeStream.TryParsePosition(lastEventId, out var after).Should().BeTrue();
        after.Should().Be(42, "a client reconnecting with the reset frame's id resumes at the head instead of being reset again");
    }

    private sealed class RecordingFanoutProvider(List<RealtimeEventDraft> drafts, bool failAppend = false) : IRealtimeFanoutProvider
    {
        public RealtimeProviderCapabilities Capabilities { get; } = new(true, true, true);

        public ValueTask<RealtimePosition> AppendAsync(
            RealtimeEventDraft draft, DbTransaction? transaction, CancellationToken cancellationToken)
        {
            if (failAppend)
            {
                return ValueTask.FromException<RealtimePosition>(new IOException("Realtime append failed."));
            }

            drafts.Add(draft);
            return ValueTask.FromResult(new RealtimePosition(RealtimeFamily.Mcp, drafts.Count));
        }

        public void Enqueue(RealtimeEventDraft draft) => throw new NotSupportedException();

        public IRealtimeStreamLease? StreamLease { get; init; }
        public int Subscriptions { get; private set; }

        public IRealtimeSubscription Subscribe(RealtimeSubscriptionRequest request)
        {
            Subscriptions++;
            return Substitute.For<IRealtimeSubscription>();
        }

        public ValueTask<IRealtimeStreamLease?> TryAcquireMcpStreamAsync(string sessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult(StreamLease);

        public ValueTask<IReadOnlyList<RealtimeEvent>> ReadPresencePageAsync(
            string scopeKey, long after, long through, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public ValueTask<RealtimeLogWindow> GetWindowAsync(RealtimeFamily family, CancellationToken cancellationToken)
            => ValueTask.FromResult(new RealtimeLogWindow(family, 0, 0));
    }

    [UnitTest]
    public void ResolveFanout_PrefersTheHostDatabaseGate_AndFallsBackToADirectProvider()
    {
        var direct = Substitute.For<IRealtimeFanoutProvider>();
        var noDatabase = Substitute.For<IOptionalRealtimeFanout>();
        noDatabase.Provider.Returns((IRealtimeFanoutProvider?)null);
        using var gated = new ServiceCollection()
            .AddSingleton<IRealtimeFanoutProvider>(_ => throw new InvalidOperationException("no database"))
            .AddSingleton(noDatabase)
            .BuildServiceProvider();
        using var ungated = new ServiceCollection().AddSingleton(direct).BuildServiceProvider();
        using var empty = new ServiceCollection().BuildServiceProvider();

        McpRealtimeStream.ResolveFanout(gated).Should().BeNull("a host without a database must not build the provider");
        McpRealtimeStream.ResolveFanout(ungated).Should().BeSameAs(direct);
        McpRealtimeStream.ResolveFanout(empty).Should().BeNull();
    }

    [UnitTest]
    public async Task RealtimeStreamSubscription_TryCompleteErrorAfterDispose_DoesNotThrowObjectDisposedException()
    {
        ChannelWriter<RealtimeDelivery>? captured = null;
        var provider = Substitute.For<IRealtimeFanoutProvider>();
        provider.Subscribe(Arg.Do<RealtimeSubscriptionRequest>(request => captured = request.Writer))
            .Returns(Substitute.For<IRealtimeSubscription>());
        var lease = Substitute.For<IRealtimeStreamLease>();

        var subscription = new RealtimeStreamSubscription(provider, "session-a", 0, lease);
        await subscription.DisposeAsync();

        var act = () => captured!.TryComplete(new IOException("late failure"));
        act.Should().NotThrow();
    }
}
