// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class JobExecutionServiceTests
{
    private static readonly Uri ProtectionEndpoint = new("http://169.254.170.2/api/task-protection/v1/state");

    [UnitTest]
    public async Task ScaleInProtection_OverlappingJobs_ProtectsUntilTheLastJobEndsThenClears()
    {
        using var agent = new RecordingAgent();
        using var protection = new EcsTaskScaleInProtection(NullLogger<EcsTaskScaleInProtection>.Instance, agent)
        {
            StateEndpoint = ProtectionEndpoint
        };

        var first = await protection.HoldAsync(TimeSpan.FromHours(1));
        var second = await protection.HoldAsync(TimeSpan.FromMinutes(10));
        await first.DisposeAsync();
        var whileSecondRuns = agent.Bodies.Count;
        await second.DisposeAsync();
        await second.DisposeAsync();

        Assert.Equal(1, whileSecondRuns);
        Assert.Equal(["{\"ProtectionEnabled\":true,\"ExpiresInMinutes\":65}", "{\"ProtectionEnabled\":false}"], agent.Bodies);
        Assert.All(agent.Requests, request => Assert.Equal((HttpMethod.Put, ProtectionEndpoint), request));
    }

    [UnitTest]
    public async Task ScaleInProtection_AgentRefuses_TheJobStillRuns()
    {
        using var agent = new RecordingAgent { Status = HttpStatusCode.BadRequest };
        using var protection = new EcsTaskScaleInProtection(NullLogger<EcsTaskScaleInProtection>.Instance, agent)
        {
            StateEndpoint = ProtectionEndpoint
        };

        var hold = await protection.HoldAsync(TimeSpan.FromMinutes(30));
        await hold.DisposeAsync();

        Assert.Equal(2, agent.Bodies.Count);
    }

    [UnitTest]
    public async Task ScaleInProtection_RefusedEnable_IsAskedAgainByTheNextJob()
    {
        using var agent = new RecordingAgent { Status = HttpStatusCode.BadRequest };
        using var protection = new EcsTaskScaleInProtection(NullLogger<EcsTaskScaleInProtection>.Instance, agent)
        {
            StateEndpoint = ProtectionEndpoint
        };

        var first = await protection.HoldAsync(TimeSpan.FromMinutes(30));
        var second = await protection.HoldAsync(TimeSpan.FromMinutes(10));
        await first.DisposeAsync();
        await second.DisposeAsync();

        Assert.Equal(2, agent.Bodies.Count(body => body.Contains("\"ProtectionEnabled\":true", StringComparison.Ordinal)));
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
        using var agent = new RecordingAgent();
        using var protection = new EcsTaskScaleInProtection(NullLogger<EcsTaskScaleInProtection>.Instance, agent);

        var hold = await protection.HoldAsync(TimeSpan.FromMinutes(30));
        await hold.DisposeAsync();

        Assert.Empty(agent.Bodies);
    }

    private sealed class RecordingAgent : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public List<string> Bodies { get; } = [];

        public List<(HttpMethod, Uri?)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri));
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(Status);
        }
    }
}
