// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    private static readonly Uri ProtectionEndpoint = new("http://169.254.170.2/api/task-protection/v1/state");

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
            Assert.True(lab.Agent.ProtectedUntil > lab.Clock.GetUtcNow() + TimeSpan.FromMinutes(100));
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
            await lab.AdvanceOneMinuteAsync();
        }

        Assert.Equal([Protect(120), Protect(120)], lab.Agent.Bodies);
        Assert.Equal(lab.Start + TimeSpan.FromMinutes(130), lab.Agent.ProtectedUntil);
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
        var supersededAt = lab.Clock.GetUtcNow();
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

        Assert.InRange(lab.Agent.ProtectedUntil, lab.Start + TimeSpan.FromMinutes(100), lab.Start + TimeSpan.FromHours(2));
    }

    [UnitTest]
    public async Task ScaleInProtection_FailedClear_IsRetriedUntilTheAgentAccepts()
    {
        using var lab = new ProtectionLab();
        var hold = await lab.Protection.HoldAsync(TimeSpan.FromHours(1));
        lab.Agent.Status = HttpStatusCode.GatewayTimeout;
        await hold.DisposeAsync();

        await lab.AdvanceOneMinuteAsync();
        lab.Agent.Status = HttpStatusCode.OK;
        await lab.AdvanceOneMinuteAsync();
        await lab.AdvanceOneMinuteAsync();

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

        for (var minute = 0; minute < 30; minute++)
        {
            await lab.AdvanceOneMinuteAsync();
        }

        Assert.Equal(10, lab.Agent.Bodies.Count(body => body == Clear));
    }

    [UnitTest]
    public async Task ScaleInProtection_AgentRefuses_TheJobStillRuns()
    {
        using var lab = new ProtectionLab();
        lab.Agent.Status = HttpStatusCode.BadRequest;

        var hold = await lab.Protection.HoldAsync(TimeSpan.FromMinutes(30));
        await hold.DisposeAsync();

        await lab.AdvanceOneMinuteAsync();

        Assert.Equal(2, lab.Agent.Bodies.Count);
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
        using var agent = new ProtectionAgent(new TransitionClock());
        using var watch = new TaskDeploymentWatch(NullLogger.Instance);
        using var protection = new EcsTaskScaleInProtection(NullLogger.Instance, watch, agent);

        var hold = await protection.HoldAsync(TimeSpan.FromMinutes(30));
        await hold.DisposeAsync();

        Assert.Empty(agent.Bodies);
    }

    private static string Protect(int minutes) => $"{{\"ProtectionEnabled\":true,\"ExpiresInMinutes\":{minutes}}}";

    private sealed class ProtectionLab : ITaskDeploymentProbe, IDisposable
    {
        private readonly TaskDeploymentWatch _watch;

        public ProtectionLab()
        {
            Start = Clock.GetUtcNow();
            Agent = new ProtectionAgent(Clock);
            _watch = new TaskDeploymentWatch(NullLogger.Instance, Clock) { Probe = this };
            Protection = new EcsTaskScaleInProtection(Log, _watch, Agent) { StateEndpoint = ProtectionEndpoint };
        }

        public TransitionClock Clock { get; } = new();

        public DateTimeOffset Start { get; }

        public Honua.Tests.Shared.RecordingLogger<EcsTaskScaleInProtection> Log { get; } = new();

        public ProtectionAgent Agent { get; }

        public EcsTaskScaleInProtection Protection { get; }

        public TaskDeploymentState State { get; set; }

        public Exception? Failure { get; init; }

        // Off the test's synchronization context the maintenance loop's continuation runs inside Advance.
        public Task AdvanceOneMinuteAsync() => Task.Run(() => Clock.Advance(TimeSpan.FromMinutes(1)));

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
    private sealed class ProtectionAgent(TransitionClock clock) : HttpMessageHandler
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
                return Answer($$$"""{"error":{"Code":"{{{ErrorCode}}}","Message":"Not set"}}""");
            }

            if (Declines)
            {
                return Answer("""{"failure":{"Detail":null,"Reason":"DEPLOYMENT_BLOCKED"}}""");
            }

            using var asked = JsonDocument.Parse(body);
            ProtectedUntil = asked.RootElement.GetProperty("ProtectionEnabled").GetBoolean()
                ? clock.GetUtcNow().AddMinutes(asked.RootElement.GetProperty("ExpiresInMinutes").GetInt32())
                : DateTimeOffset.MinValue;
            return Answer("""{"protection":{"ProtectionEnabled":true}}""");
        }

        private HttpResponseMessage Answer(string json) => new(Status) { Content = new StringContent(json) };
    }
}
