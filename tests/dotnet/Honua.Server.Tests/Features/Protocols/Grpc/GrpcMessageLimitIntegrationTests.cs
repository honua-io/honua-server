// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Collection("Database")]
[Protocol(TestProtocols.Grpc)]
[Operation(Operations.ApplyEdits)]
public sealed class GrpcMessageLimitIntegrationTests(GrpcMessageLimitIntegrationTests.KestrelHost host)
    : IClassFixture<GrpcMessageLimitIntegrationTests.KestrelHost>
{
    private const string Service = "geospatial.v1.FeatureService";
    private const string TooManyFeatures = "Too many features in a single edit operation. Maximum per operation: 500.";
    private const int AddsField = 3;

    public enum Caller
    {
        Anonymous,

        SignedIn,
    }

    private static readonly Marshaller<byte[]> Bytes = Marshallers.Create(static bytes => bytes, static bytes => bytes);

    // Sends bytes as they are, so the client does not create the entries either.
    private static readonly Method<byte[], byte[]> ApplyEditsBytes = new(MethodType.Unary, Service, "ApplyEdits", Bytes, Bytes);

    private static readonly Method<byte[], byte[]> SubmitJobBytes =
        new(MethodType.Unary, "geospatial.v1.ProcessService", "SubmitJob", Bytes, Bytes);

    private static readonly Method<byte[], byte[]> QueryFeaturesStreamBytes =
        new(MethodType.ServerStreaming, Service, "QueryFeaturesStream", Bytes, Bytes);

    private static readonly Method<byte[], byte[]> GetElevationProfileBytes =
        new(MethodType.Unary, "geospatial.v1.ElevationService", "GetElevationProfile", Bytes, Bytes);

    private static readonly Method<byte[], byte[]> CheckHealthBytes =
        new(MethodType.Unary, "grpc.health.v1.Health", "Check", Bytes, Bytes);

    // A real listener enforces the request body limit, which the in-memory server does not.
    public sealed class KestrelHost : IAsyncLifetime
    {
        private GrpcChannel? _channel;

        internal WebAppFixture Fixture { get; } = new WebAppFixture()
            .UseKestrel()
            .ConfigureWebHost(static builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            });

        internal CallInvoker Calls { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            await Fixture.InitializeAsync();
            _channel = GrpcChannel.ForAddress(Fixture.Client.BaseAddress!, new GrpcChannelOptions
            {
                HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
                HttpVersion = HttpVersion.Version11,
                HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
                MaxSendMessageSize = null,
            });
            Calls = _channel.CreateCallInvoker();
        }

        public async Task DisposeAsync()
        {
            _channel?.Dispose();
            await Fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData(Caller.Anonymous, null)]
    [InlineData(Caller.Anonymous, "gzip")]
    [InlineData(Caller.SignedIn, null)]
    [InlineData(Caller.SignedIn, "gzip")]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_BeyondTheFeatureLimit_IsRefused(Caller caller, string? encoding)
    {
        var refusal = await RefusalAsync(GrpcWireMessages.EmptyEntries(AddsField, 400_000), Headers(caller, encoding));

        refusal.StatusCode.Should().Be(StatusCode.InvalidArgument);
        refusal.Detail.Should().Be(TooManyFeatures);
    }

    [IntegrationTheory]
    [InlineData(Caller.Anonymous, 1_048_576)]
    [InlineData(Caller.SignedIn, 16_777_216)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_ExpandedMessageOverTheCeiling_IsRefused(Caller caller, int ceiling)
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = new string('s', ceiling + 1) };

        var refusal = await RefusalAsync(request.ToByteArray(), Headers(caller, "gzip"));

        refusal.StatusCode.Should().Be(StatusCode.ResourceExhausted);
        refusal.Detail.Should().Be($"Received message exceeds the maximum message size of {ceiling} bytes.");
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_AnonymousBodyOverTheReadOnlyCeiling_IsRefusedWithoutReadingTheMessage()
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = "missing", IdempotencyKey = new string('k', 2_000_000) };

        var anonymous = await RefusalAsync(request.ToByteArray(), Headers(Caller.Anonymous, encoding: null));
        var signedIn = await RefusalAsync(request.ToByteArray(), Headers(Caller.SignedIn, encoding: null));

        anonymous.StatusCode.Should().Be(StatusCode.ResourceExhausted);
        anonymous.Detail.Should().Be("Received message exceeds the maximum message size of 1048576 bytes.");
        signedIn.StatusCode.Should().Be(StatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.ProcessService/SubmitJob")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.ProcessService/SubmitJob")]
    public async Task SubmitJob_PlanBeyondTheEntryLimit_IsRefused()
    {
        var plan = GrpcWireMessages.Entry(1, GrpcWireMessages.EmptyEntries(field: 4, count: 1_100_000));
        using var call = host.Calls.AsyncUnaryCall(
            SubmitJobBytes, host: null, new CallOptions(Headers(Caller.SignedIn, encoding: null)), plan);

        await ShouldEndWithTooManyEntriesAsync(() => call.ResponseAsync, limit: 1_048_576);
    }

    [IntegrationTest]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeaturesStream")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_MessageBeyondTheEntryLimit_IsRefused()
    {
        var query = GrpcWireMessages.EmptyEntries(field: 900, count: 300_000);
        using var call = host.Calls.AsyncServerStreamingCall(
            QueryFeaturesStreamBytes, host: null, new CallOptions(Headers(Caller.Anonymous, encoding: null)), query);

        await ShouldEndWithTooManyEntriesAsync(() => call.ResponseStream.MoveNext(CancellationToken.None), limit: 65_536);
    }

    [IntegrationTheory]
    [InlineData(Caller.Anonymous, null, 65_536)]
    [InlineData(Caller.Anonymous, "gzip", 65_536)]
    [InlineData(Caller.SignedIn, "gzip", 1_048_576)]
    [Endpoint("POST /geospatial.v1.ElevationService/GetElevationProfile")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.ElevationService/GetElevationProfile")]
    public async Task GetElevationProfile_LineBeyondTheEntryLimit_IsRefused(Caller caller, string? encoding, int limit)
    {
        using var call = host.Calls.AsyncUnaryCall(
            GetElevationProfileBytes, host: null, new CallOptions(Headers(caller, encoding)), GrpcWireMessages.ElevationLine(limit + 1));

        await ShouldEndWithTooManyEntriesAsync(() => call.ResponseAsync, limit);
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("gzip")]
    [Endpoint("POST /grpc.health.v1.Health/Check")]
    public async Task HealthCheck_MessageOverItsSizeLimit_IsRefused(string? encoding)
    {
        using var small = host.Calls.AsyncUnaryCall(
            CheckHealthBytes, host: null, new CallOptions(Headers(Caller.Anonymous, encoding)), []);
        using var large = host.Calls.AsyncUnaryCall(
            CheckHealthBytes, host: null, new CallOptions(Headers(Caller.Anonymous, encoding)), GrpcWireMessages.EmptyEntries(field: 1, count: 4_000));

        await small.ResponseAsync;
        var refusal = (await FluentActions.Awaiting(() => large.ResponseAsync).Should().ThrowAsync<RpcException>()).Which.Status;
        refusal.StatusCode.Should().Be(StatusCode.ResourceExhausted);
        refusal.Detail.Should().Be("Received message exceeds the maximum message size of 4096 bytes.");
    }

    private static async Task ShouldEndWithTooManyEntriesAsync(Func<Task> receive, int limit)
    {
        var status = (await receive.Should().ThrowAsync<RpcException>()).Which.Status;
        status.StatusCode.Should().Be(StatusCode.InvalidArgument);
        status.Detail.Should().Be($"Too many entries in a single message. Maximum per message: {limit}.");
    }

    private async Task<Status> RefusalAsync(byte[] message, Metadata headers)
    {
        using var call = host.Calls.AsyncUnaryCall(ApplyEditsBytes, host: null, new CallOptions(headers), message);
        var act = async () => await call.ResponseAsync;
        return (await act.Should().ThrowAsync<RpcException>()).Which.Status;
    }

    private Metadata Headers(Caller caller, string? encoding)
    {
        var headers = new Metadata { { "X-Honua-Test-Schema", host.Fixture.CurrentSchema! } };
        if (caller == Caller.SignedIn)
        {
            headers.Add("X-API-Key", WebAppFixture.SharedAdminPassword);
        }

        if (encoding is not null)
        {
            headers.Add("grpc-internal-encoding-request", encoding);
        }

        return headers;
    }
}
