// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class Wave15AuditRegressionTests
{
    [UnitTheory]
    [InlineData("999")]
    [InlineData("-1")]
    public async Task ScheduledTickEndpoint_UndefinedNumericKind_ReturnsBadRequest(string kind)
    {
        const string token = "wave15-test-token";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlPlane:TriggerMode"] = "Event"
            })
            .Build();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.Configure<ControlPlaneTriggerOptions>(opts => opts.ScheduledTickToken = token);
        builder.Services.AddSingleton<IScheduledTickDispatcher>(new ThrowingDispatcher());

        await using var app = builder.Build();
        app.MapScheduledTickEndpoints(config);
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, ScheduledTickEndpoints.RoutePath)
        {
            Content = new StringContent($"{{\"kind\":\"{kind}\"}}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(ScheduledTickEndpoints.TokenHeader, token);

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().Contain("scheduled_tick_kind_unknown");
    }

    [UnitTheory]
    [InlineData("999")]
    [InlineData("-1")]
    public void DeployControlEndpoints_UndefinedNumericPriority_IsRejected(string rawPriority)
    {
        var method = typeof(DeployControlEndpoints).GetMethod(
            "TryParsePriority",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        object?[] args = [rawPriority, OperationPriority.Normal];
        var accepted = (bool)method!.Invoke(null, args)!;

        accepted.Should().BeFalse();
    }

    private sealed class ThrowingDispatcher : IScheduledTickDispatcher
    {
        public Task RunTickAsync(ScheduledTickKind kind, CancellationToken cancellationToken = default)
            => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No handler registered.");
    }
}
