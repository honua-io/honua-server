// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Admission;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Inference;
using Honua.TestKit.Attributes;
using Honua.TestKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Geoprocessing.UnitTests.Features.Geoprocessing.Inference;

[SecurityTest]
public sealed class ImageryInferenceHttpClientHandlerTests
{
    [UnitTest]
    public void AddGeoprocessing_ImageryInferenceHttpClient_DisablesRedirectsAndProxyInheritance()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeoprocessing(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var handler = UnwrapPrimaryHandler(provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(HttpImageryInferenceClient.HttpClientName));

        var sockets = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.UseProxy.Should().BeFalse();
        sockets.ConnectCallback.Should().BeNull();
    }

    [UnitTest]
    public async Task AddGeoprocessing_ImageryInferencePinOutboundDnsEnabled_ConfiguresPinnedDnsConnectorAndRejectsLoopback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Geoprocessing:ImageryInference:PinOutboundDns"] = "true",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeoprocessing(configuration);
        using var provider = services.BuildServiceProvider();

        var handler = UnwrapPrimaryHandler(provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(HttpImageryInferenceClient.HttpClientName));

        var sockets = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.UseProxy.Should().BeFalse();
        sockets.ConnectCallback.Should().NotBeNull();

        using var client = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(HttpImageryInferenceClient.HttpClientName);
        var act = () => client.GetAsync(new Uri("http://127.0.0.1:1/"));

        await act.Should().ThrowAsync<HttpRequestException>()
            .WithMessage("*private, loopback, or unresolvable*");
    }

    [UnitTest]
    public async Task InferAsync_AdmissionPermitTokenCancelledWhileCallerActive_ThrowsImageryInferenceException()
    {
        using var permitCts = new CancellationTokenSource();
        using var callerCts = new CancellationTokenSource();
        var handler = new CancelPermitOnSendHandler(permitCts);
        using var httpClient = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(httpClient);
        var logger = new RecordingInferenceLogger();
        var client = new HttpImageryInferenceClient(
            factory,
            logger,
            admission: new PermitTokenAdmission(permitCts.Token));

        var options = new ImageryInferenceOptions
        {
            Provider = HttpImageryInferenceClient.ProviderId,
            Endpoint = "https://inference.example/v1",
            TimeoutSeconds = 300
        };
        options.Disclosure.Approvals.Add(new AiDisclosureApproval
        {
            Provider = HttpImageryInferenceClient.ProviderId,
            Kind = "http",
            Destination = options.Endpoint,
            Model = "approved-model",
            UseCase = "imagery-inference",
            DataClassification = "unclassified"
        });
        var request = new ImageryInferenceRequest
        {
            ExecutionContext = RecordingAiAdmission.Context("imagery-inference"),
            Model = "approved-model",
            Task = "classification",
            ImageBytes = [1, 2, 3],
            MaxArtifactBytes = 1024
        };

        var act = () => client.InferAsync(options, request, callerCts.Token);

        await act.Should().ThrowAsync<ImageryInferenceException>()
            .WithMessage("*admission*");
        logger.Entries.Should().Contain(entry => entry.Level >= LogLevel.Warning);
    }

    [UnitTest]
    public async Task InferAsync_AdmissionDenied_LogsAdmissionCode()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var logger = new RecordingInferenceLogger();
        var admission = new RecordingAiAdmission { DenialCode = "invalid_policy" };
        var client = new HttpImageryInferenceClient(factory, logger, admission: admission);
        var options = new ImageryInferenceOptions
        {
            Provider = HttpImageryInferenceClient.ProviderId,
            Endpoint = "https://inference.example/v1"
        };
        options.Disclosure.Approvals.Add(new AiDisclosureApproval
        {
            Provider = HttpImageryInferenceClient.ProviderId,
            Kind = "http",
            Destination = options.Endpoint,
            Model = "approved-model",
            UseCase = "imagery-inference",
            DataClassification = "unclassified"
        });
        var request = new ImageryInferenceRequest
        {
            ExecutionContext = RecordingAiAdmission.Context("imagery-inference"),
            Model = "approved-model",
            Task = "classification",
            ImageBytes = [1, 2, 3],
            MaxArtifactBytes = 1024
        };

        var act = () => client.InferAsync(options, request, CancellationToken.None);

        await act.Should().ThrowAsync<ImageryInferenceException>();
        logger.Entries.Should().Contain(entry =>
            entry.Level >= LogLevel.Warning
            && entry.Message.Contains("invalid_policy", StringComparison.Ordinal));
    }

    private sealed class CancelPermitOnSendHandler(CancellationTokenSource permitCts) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await permitCts.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private sealed class PermitTokenAdmission(CancellationToken permitToken) : IAiExecutionAdmission
    {
        public Task<IAiExecutionPermit> AcquireAsync(AiExecutionContext context, CancellationToken cancellationToken)
            => Task.FromResult<IAiExecutionPermit>(new Permit(permitToken));

        public Task<AiFinancialPriceBasis?> GetFinancialBasisAsync(AiExecutionContext context, CancellationToken cancellationToken)
            => Task.FromResult<AiFinancialPriceBasis?>(null);

        public Task<IAiExecutionPermit> AcquireAsync(AiExecutionContext context, AiFinancialRequest request, CancellationToken cancellationToken)
            => AcquireAsync(context, cancellationToken);

        private sealed class Permit(CancellationToken token) : IAiExecutionPermit
        {
            public CancellationToken Token => token;
            public bool HasFinancialReservation => false;
            public Task RecordFinancialUsageAsync(AiFinancialUsage usage, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task BeginInvocationAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task EnsureCurrentAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task AuthorizeSendAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingInferenceLogger : ILogger<HttpImageryInferenceClient>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    private static HttpMessageHandler UnwrapPrimaryHandler(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        return handler;
    }
}
