// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class AdminOperationChangeComparisonTests
{
    [UnitTest]
    public async Task EnrichDiffAsync_WhenLoopbackTimesOutWithoutSession_ShowsCurrentValuesUnavailable()
    {
        using var handler = new ThrowingMessageHandler(_ =>
            new TaskCanceledException("Loopback HttpClient timed out.", new TimeoutException()));
        await using var harness = CreateLoopbackHarness(handler);
        string[] storedDiff = ["Mode: apply", "Target operation: admin.layer.display.set", "stored line"];

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDisplaySetProposal(),
            storedDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        result.Should().Contain("\"displayField\": current unavailable -> new \"new_name\"");
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenCallerCancelsRequest_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var handler = new ThrowingMessageHandler(ct => new TaskCanceledException("Caller canceled.", null, ct));
        await using var harness = CreateLoopbackHarness(handler, cts.Token);
        string[] storedDiff = ["Mode: apply", "Target operation: admin.layer.display.set", "stored line"];

        var act = () => AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDisplaySetProposal(),
            storedDiff,
            harness.Context);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static LoopbackHarness CreateLoopbackHarness(HttpMessageHandler handler, CancellationToken requestAborted = default)
    {
        var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(AdminApiOperationExecutor.HttpClientName).Returns(httpClient);
        var services = new ServiceCollection().AddSingleton(httpClientFactory).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = requestAborted };
        context.Connection.LocalPort = 5000;
        context.Request.Host = new HostString("localhost", 5000);
        return new LoopbackHarness(httpClient, services, context);
    }

    private sealed class LoopbackHarness(HttpClient client, ServiceProvider services, DefaultHttpContext context) : IAsyncDisposable
    {
        public DefaultHttpContext Context { get; } = context;

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return services.DisposeAsync();
        }
    }

    private sealed class ThrowingMessageHandler(Func<CancellationToken, Exception> exceptionFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(exceptionFactory(cancellationToken));
    }
}
