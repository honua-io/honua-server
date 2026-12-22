// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class EndpointDeclaredLimitsTests
{
    private static readonly TimeSpan WellPastTheTimeout = TimeSpan.FromMilliseconds(200);

    // Cancellation ends this wait early; the length only leaves room for a late timer on a busy machine.
    private static readonly TimeSpan UntilCancelled = TimeSpan.FromSeconds(30);

    private const long ArtifactCeiling = 64L * 1024 * 1024;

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
        var cancelled = await RunPastRequestTimeoutAsync(metadata, WellPastTheTimeout);

        cancelled.Should().BeFalse("a {0} outlives the request timeout", kind);
    }

    [UnitTest]
    public async Task RequestTimeout_OnUnaryGrpcCall_CancelsTheRequest()
        => (await RunPastRequestTimeoutAsync(GrpcMethod(MethodType.Unary), UntilCancelled)).Should().BeTrue();

    [UnitTest]
    public async Task RequestTimeout_AfterAResponseWithAKnownLengthStarts_LetsTheTransferFinish()
        => (await RunPastRequestTimeoutAfterTheResponseStartsAsync(contentLength: 4096)).Should().BeFalse();

    [UnitTest]
    public async Task RequestTimeout_AfterAResponseOfUnknownLengthStarts_CancelsTheTransfer()
        => (await RunPastRequestTimeoutAfterTheResponseStartsAsync(contentLength: null)).Should().BeTrue();

    private static async Task<bool> RunPastRequestTimeoutAfterTheResponseStartsAsync(long? contentLength)
    {
        var limits = new LimitsOptions { Connections = new ConnectionLimits { RequestTimeout = TimeSpan.FromMilliseconds(40) } };
        var context = Request(HttpMethods.Get);
        var response = new StartableResponseFeature();
        context.Features.Set<IHttpResponseFeature>(response);
        var cancelled = false;

        await Limits(limits, async current =>
        {
            current.Response.ContentLength = contentLength;
            await response.StartAsync();
            cancelled = await IsCancelledAsync(current, contentLength is null ? UntilCancelled : WellPastTheTimeout);
        }).InvokeAsync(context);

        return cancelled;
    }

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

    [UnitTest]
    public async Task DeclaredUploadCeiling_IsAppliedWhateverThePath()
    {
        var bodyLimit = new BodyLimitFeature();
        var context = Request(
            HttpMethods.Put, new AllowAnonymousAttribute(), StreamedUploadEndpointMetadata.WithCeiling(ArtifactCeiling));
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(bodyLimit);
        context.Request.ContentLength = ArtifactCeiling;
        var called = false;

        await Limits(new LimitsOptions(), _ => { called = true; return Task.CompletedTask; }).InvokeAsync(context);

        called.Should().BeTrue();
        bodyLimit.MaxRequestBodySize.Should().Be(ArtifactCeiling);
    }

    [UnitTest]
    public async Task AnonymousClamp_WhenTheHandlerValidatesTheCredential_KeepsTheDeclaredUploadCeiling()
        => (await ReachesHandlerThroughAnonymousClampAsync(
            new AllowAnonymousAttribute(),
            StreamedUploadEndpointMetadata.WithCeiling(ArtifactCeiling),
            new EndpointValidatesApiKeyHeader())).Should().BeTrue();

    [UnitTest]
    public async Task AnonymousClamp_WhenNothingValidatesTheCredential_RefusesTheDeclaredUploadCeiling()
        => (await ReachesHandlerThroughAnonymousClampAsync(
            new AllowAnonymousAttribute(),
            StreamedUploadEndpointMetadata.WithCeiling(ArtifactCeiling))).Should().BeFalse();

    private static async Task<bool> ReachesHandlerThroughAnonymousClampAsync(params object[] metadata)
    {
        var context = Request(HttpMethods.Put, metadata);
        context.Request.ContentLength = ArtifactCeiling;
        var called = false;

        await new AnonymousImportPayloadClampMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            Options.Create(new LimitsOptions())).InvokeAsync(context);

        return called;
    }

    private static async Task<bool> RunPastRequestTimeoutAsync(object metadata, TimeSpan longestWait)
    {
        var limits = new LimitsOptions { Connections = new ConnectionLimits { RequestTimeout = TimeSpan.FromMilliseconds(40) } };
        var cancelled = false;
        await Limits(limits, async current =>
        {
            cancelled = await IsCancelledAsync(current, longestWait);
        }).InvokeAsync(Request(HttpMethods.Get, metadata));
        return cancelled;
    }

    private static async Task<bool> IsCancelledAsync(HttpContext current, TimeSpan longestWait)
    {
        await Task.Delay(longestWait, current.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return current.RequestAborted.IsCancellationRequested;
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

    private sealed class StartableResponseFeature : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];
        private bool _started;

        public override bool HasStarted => _started;

        public override void OnStarting(Func<object, Task> callback, object state) => _onStarting.Add((callback, state));

        public async Task StartAsync()
        {
            _started = true;
            foreach (var (callback, state) in _onStarting)
            {
                await callback(state);
            }
        }
    }

    private sealed class BodyLimitFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; }
    }
}
