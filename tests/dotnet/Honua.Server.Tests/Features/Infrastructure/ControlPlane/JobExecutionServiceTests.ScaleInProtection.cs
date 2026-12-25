// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    private static readonly Uri ProtectionEndpoint = new("http://169.254.170.2/api/task-protection/v1/state");

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Clear = "{\"ProtectionEnabled\":false}";

    [UnitTest]
    public async Task ScaleInProtection_OverlappingJobs_ProtectsUntilTheLastJobEndsThenClears()
    {
        using var lab = new ProtectionLab();

        var first = await lab.Protection.HoldAsync(TimeSpan.FromHours(1));
        var second = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(10));
        await first.DisposeAsync();
        var whileSecondRuns = lab.Agent.Bodies.Count;
        await second.DisposeAsync();
        await second.DisposeAsync();

        Assert.Equal(1, whileSecondRuns);
        Assert.Equal([Protect(65), Clear], lab.Agent.Bodies);
        Assert.All(lab.Agent.Requests, request => Assert.Equal((HttpMethod.Put, ProtectionEndpoint), request));
    }

    [UnitTest]
    public async Task ScaleInProtection_DayLongJobOnTheCurrentDeployment_StaysProtectedByRenewal()
    {
        using var lab = new ProtectionLab { State = TaskDeploymentState.Current };
        await using var hold = await lab.Protection.HoldAsync(TimeSpan.FromHours(24));

        for (var minute = 1; minute <= 600; minute++)
        {
            Assert.True(lab.Agent.ProtectedUntil > lab.Clock.Now + TimeSpan.FromMinutes(100));
            await lab.AdvanceOneMinuteAsync();
        }

        Assert.InRange(lab.Agent.Bodies.Count, 2, 62);
    }

    [UnitTest]
    public async Task ScaleInProtection_RunningJob_IsRenewedByItsOwnTimer()
    {
        using var lab = new ProtectionLab { State = TaskDeploymentState.Current };
        await using var hold = await lab.Protection.HoldAsync(TimeSpan.FromHours(24));

        for (var minute = 0; minute < 10; minute++)
        {
            await lab.Clock.FireNextTimerAsync();
        }

        await lab.Clock.WaitForTimerAsync();
        Assert.Equal([Protect(120), Protect(120)], lab.Agent.Bodies);
        Assert.Equal(Start + TimeSpan.FromMinutes(130), lab.Agent.ProtectedUntil);
    }

    [UnitTest]
    public async Task ScaleInProtection_DayLongJobOnASupersededDeployment_EndsWithinTwoHours()
    {
        using var lab = new ProtectionLab { State = TaskDeploymentState.Current };
        await using var hold = await lab.Protection.HoldAsync(TimeSpan.FromHours(24));
        for (var minute = 0; minute < 300; minute++)
        {
            await lab.AdvanceOneMinuteAsync();
        }

        lab.State = TaskDeploymentState.Superseded;
        var supersededAt = lab.Clock.Now;
        for (var minute = 0; minute < 300; minute++)
        {
            await lab.AdvanceOneMinuteAsync();
        }

        Assert.InRange(lab.Agent.ProtectedUntil - supersededAt, TimeSpan.FromMinutes(100), TimeSpan.FromHours(2));
    }

    [UnitTest]
    public async Task ScaleInProtection_UnreadableDeploymentWithOverlappingJobs_EndsTwoHoursAfterTheFirst()
    {
        using var lab = new ProtectionLab { Failure = new InvalidOperationException("denied") };
        var hold = await lab.Protection.HoldAsync(TimeSpan.FromHours(24));
        for (var job = 0; job < 10; job++)
        {
            for (var minute = 0; minute < 30; minute++)
            {
                await lab.AdvanceOneMinuteAsync();
            }

            var next = await lab.Protection.HoldAsync(TimeSpan.FromHours(24));
            await hold.DisposeAsync();
            hold = next;
        }

        Assert.InRange(lab.Agent.ProtectedUntil, Start + TimeSpan.FromMinutes(100), Start + TimeSpan.FromHours(2));
    }

    [UnitTest]
    public async Task ScaleInProtection_FailedClear_IsRetriedUntilTheAgentAccepts()
    {
        using var lab = new ProtectionLab();
        var hold = await lab.Protection.HoldAsync(TimeSpan.FromHours(1));
        lab.Agent.Status = HttpStatusCode.GatewayTimeout;
        await hold.DisposeAsync();

        var retryAfterFailure = await lab.AdvanceOneMinuteAsync();
        lab.Agent.Status = HttpStatusCode.OK;
        var retryAfterSuccess = await lab.AdvanceOneMinuteAsync();

        Assert.True(retryAfterFailure);
        Assert.False(retryAfterSuccess);
        Assert.Equal([Protect(65), Clear, Clear, Clear], lab.Agent.Bodies);
        Assert.Equal(DateTimeOffset.MinValue, lab.Agent.ProtectedUntil);
    }

    [UnitTest]
    public async Task ScaleInProtection_ClearThatNeverSucceeds_StopsWhenTheProtectionExpires()
    {
        using var lab = new ProtectionLab();
        var hold = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(5));
        lab.Agent.Declines = true;
        await hold.DisposeAsync();

        var attempts = 1;
        while (await lab.AdvanceOneMinuteAsync())
        {
            attempts++;
        }

        Assert.Equal(10, attempts);
    }

    [UnitTest]
    public async Task ScaleInProtection_AgentRefuses_TheJobStillRuns()
    {
        using var lab = new ProtectionLab();
        lab.Agent.Status = HttpStatusCode.BadRequest;

        var hold = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(30));
        await hold.DisposeAsync();

        Assert.Equal(2, lab.Agent.Bodies.Count);
        Assert.False(await lab.AdvanceOneMinuteAsync());
    }

    [UnitTest]
    public async Task ScaleInProtection_RefusedEnable_IsAskedAgainByTheNextJob()
    {
        using var lab = new ProtectionLab();
        lab.Agent.Status = HttpStatusCode.BadRequest;

        Assert.Equal(2, await CountEnablesOfTwoOverlappingJobsAsync(lab));
    }

    [UnitTest]
    public async Task ScaleInProtection_EnableDeclinedWithStatus200_IsAskedAgainByTheNextJob()
    {
        using var lab = new ProtectionLab();
        lab.Agent.Declines = true;

        Assert.Equal(2, await CountEnablesOfTwoOverlappingJobsAsync(lab));
    }

    [UnitTest]
    public async Task ScaleInProtection_EcsDeclines_LogsItsReasonWithoutThePermissionHint()
    {
        using var lab = new ProtectionLab();
        lab.Agent.Declines = true;

        await using var hold = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(30));

        var message = Assert.Single(lab.Log.Messages);
        Assert.Contains("DEPLOYMENT_BLOCKED", message, StringComparison.Ordinal);
        Assert.DoesNotContain("ecs:UpdateTaskProtection", message, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task ScaleInProtection_AccessDenied_LogsThePermissionHint()
    {
        using var lab = new ProtectionLab();
        lab.Agent.Status = HttpStatusCode.BadRequest;
        lab.Agent.ErrorCode = "AccessDeniedException";

        await using var hold = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(30));

        Assert.Contains("ecs:UpdateTaskProtection", Assert.Single(lab.Log.Messages), StringComparison.Ordinal);
    }

    private static async Task<int> CountEnablesOfTwoOverlappingJobsAsync(ProtectionLab lab)
    {
        var first = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(30));
        var second = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(10));
        await first.DisposeAsync();
        await second.DisposeAsync();
        return lab.Agent.Bodies.Count(body => body.Contains("\"ProtectionEnabled\":true", StringComparison.Ordinal));
    }

    [UnitTest]
    public void ScaleInProtection_CreateAgentHandler_DisablesAutoRedirectAndProxy()
    {
        using var handler = EcsTaskScaleInProtection.CreateAgentHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
    }

    [UnitTest]
    public async Task ScaleInProtection_OutsideEcs_CallsNothing()
    {
        using var agent = new ProtectionAgent(new ProtectionClock());
        using var watch = new TaskDeploymentWatch(NullLogger.Instance);
        using var protection = new EcsTaskScaleInProtection(NullLogger.Instance, watch, agent);

        var hold = await protection.HoldAsync(TimeSpan.FromMinutes(30));
        await hold.DisposeAsync();

        Assert.Empty(agent.Bodies);
    }

    private static string Protect(int minutes) => $"{{\"ProtectionEnabled\":true,\"ExpiresInMinutes\":{minutes}}}";

    private sealed class ProtectionClock : TimeProvider
    {
        private readonly Channel<(Action Fire, TimeSpan DueTime)> _timers = Channel.CreateUnbounded<(Action, TimeSpan)>();

        public DateTimeOffset Now { get; set; } = Start;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers.Writer.TryWrite((() => callback(state), dueTime));
            return Substitute.For<ITimer>();
        }

        public async Task FireNextTimerAsync()
        {
            await WaitForTimerAsync();
            Assert.True(_timers.Reader.TryRead(out var timer));
            Now += timer.DueTime;
            timer.Fire();
        }

        public async Task WaitForTimerAsync()
            => Assert.True(await _timers.Reader.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private sealed class ProtectionLab : ITaskDeploymentProbe, IDisposable
    {
        private readonly TaskDeploymentWatch _watch;

        public ProtectionLab()
        {
            Agent = new ProtectionAgent(Clock);
            _watch = new TaskDeploymentWatch(NullLogger.Instance, Clock) { Probe = this };
            Protection = new EcsTaskScaleInProtection(Log, _watch, Agent) { StateEndpoint = ProtectionEndpoint };
        }

        public ProtectionClock Clock { get; } = new();

        public RecordingLogger<EcsTaskScaleInProtection> Log { get; } = new();

        public ProtectionAgent Agent { get; }

        public EcsTaskScaleInProtection Protection { get; }

        public TaskDeploymentState State { get; set; }

        public Exception? Failure { get; init; }

        public async Task<bool> AdvanceOneMinuteAsync()
        {
            Clock.Now += TimeSpan.FromMinutes(1);
            return await Protection.MaintainAsync();
        }

        public Task<TaskDeploymentState> ReadAsync(CancellationToken cancellationToken)
            => Failure is null ? Task.FromResult(State) : Task.FromException<TaskDeploymentState>(Failure);

        public void Dispose()
        {
            Protection.Dispose();
            _watch.Dispose();
            Agent.Dispose();
        }
    }

    // Answers as the ECS agent does: a request ECS declines is a 200 with a "failure" object.
    private sealed class ProtectionAgent(ProtectionClock clock) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string ErrorCode { get; set; } = "RequestCanceled";

        public bool Declines { get; set; }

        public DateTimeOffset ProtectedUntil { get; private set; }

        public List<string> Bodies { get; } = [];

        public List<(HttpMethod, Uri?)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri));
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            if (Status != HttpStatusCode.OK)
            {
                return Answer($$"""{"error":{"Code":"{{ErrorCode}}","Message":"Not set"}}""");
            }

            if (Declines)
            {
                return Answer("""{"failure":{"Detail":null,"Reason":"DEPLOYMENT_BLOCKED"}}""");
            }

            using var asked = JsonDocument.Parse(body);
            ProtectedUntil = asked.RootElement.GetProperty("ProtectionEnabled").GetBoolean()
                ? clock.Now.AddMinutes(asked.RootElement.GetProperty("ExpiresInMinutes").GetInt32())
                : DateTimeOffset.MinValue;
            return Answer("""{"protection":{"ProtectionEnabled":true}}""");
        }

        private HttpResponseMessage Answer(string json) => new(Status) { Content = new StringContent(json) };
    }
}
