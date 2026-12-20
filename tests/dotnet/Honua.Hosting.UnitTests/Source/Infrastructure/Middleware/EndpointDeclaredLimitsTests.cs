// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class EndpointDeclaredLimitsTests
{
    public static TheoryData<string, object> UntimedEndpoints => new()
    {
        { "long-lived stream", LongLivedStreamEndpointMetadata.Instance },
        { "gRPC server stream", GrpcMethod(MethodType.ServerStreaming) },
        { "file download", StreamedDownloadEndpointMetadata.Instance },
    };

    [UnitTheory]
    [MemberData(nameof(UntimedEndpoints))]
    public async Task RequestTimeout_OnUntimedEndpoint_LeavesTheResponseRunning(string kind, object metadata)
    {
        var cancelled = await RunPastRequestTimeoutAsync(metadata);

        cancelled.Should().BeFalse("a {0} outlives the request timeout", kind);
    }

    [UnitTest]
    public async Task RequestTimeout_OnUnaryGrpcCall_CancelsTheRequest()
        => (await RunPastRequestTimeoutAsync(GrpcMethod(MethodType.Unary))).Should().BeTrue();

    [UnitTest]
    public async Task ClientDisconnect_OnUntimedEndpoint_StillCancelsTheRequest()
    {
        using var client = new CancellationTokenSource();
        var context = Request(HttpMethods.Get, LongLivedStreamEndpointMetadata.Instance);
        context.RequestAborted = client.Token;
        var observed = false;

        await Limits(new LimitsOptions(), async current =>
        {
            await client.CancelAsync();
            observed = current.RequestAborted.IsCancellationRequested;
        }).InvokeAsync(context);

        observed.Should().BeTrue();
    }

    private static async Task<bool> RunPastRequestTimeoutAsync(object metadata)
    {
        var limits = new LimitsOptions { Connections = new ConnectionLimits { RequestTimeout = TimeSpan.FromMilliseconds(40) } };
        var cancelled = false;
        await Limits(limits, async current =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None);
            cancelled = current.RequestAborted.IsCancellationRequested;
        }).InvokeAsync(Request(HttpMethods.Get, metadata));
        return cancelled;
    }

    private static LimitsEnforcementMiddleware Limits(LimitsOptions limits, RequestDelegate next)
        => new(next, NullLogger<LimitsEnforcementMiddleware>.Instance, Options.Create(limits));

    private static DefaultHttpContext Request(string method, params object[] metadata)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity()),
        };
        context.Request.Method = method;
        context.Request.Path = "/declared";
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "declared"));
        return context;
    }

    private static GrpcMethodMetadata GrpcMethod(MethodType type)
    {
        var marshaller = Marshallers.Create(static (byte[] value) => value, static value => value);
        return new GrpcMethodMetadata(
            typeof(EndpointDeclaredLimitsTests),
            new Method<byte[], byte[]>(type, "test.v1.TestService", "Call", marshaller, marshaller));
    }
}
