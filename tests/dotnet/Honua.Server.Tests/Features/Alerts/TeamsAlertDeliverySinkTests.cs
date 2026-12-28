// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Alerts;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class TeamsAlertDeliverySinkTests
{
    // Destination is an IP literal so the sink's outbound SSRF guard does not perform a live DNS
    // lookup; see AlertTestFixtures.RoutableWebhookBaseUrl.
    private static AlertDeliveryOptions CreateOptionsWithTeams(
        string webhookUrl = AlertTestFixtures.RoutableWebhookBaseUrl + "/webhook/xxx") =>
        new()
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Teams = new TeamsChannelOptions { WebhookUrl = webhookUrl }
            }
        };

    [UnitTest]
    public async Task DeliverAsync_WithNoWebhookUrlConfigured_ReturnsNonRetryableFailure()
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        var sink = new TeamsAlertDeliverySink(httpClientFactory, Options.Create(new AlertDeliveryOptions()));

        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.Contains("not configured", result.Error, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task DeliverAsync_WithTransientResolutionFailure_ReturnsRetryableFailure()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-teams").Returns(client);

        var sink = new TeamsAlertDeliverySink(
            httpClientFactory,
            Options.Create(CreateOptionsWithTeams(AlertTestFixtures.HostnameWebhookBaseUrl + "/webhook/xxx")),
            destinationGuard: AlertTestFixtures.GuardWithUnavailableResolver());

        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.True(result.Retryable);
        httpClientFactory.DidNotReceive().CreateClient("alerts-teams");
    }

    [UnitTest]
    public async Task DeliverAsync_WithWebhookUrlResolvingToPrivateAddress_ReturnsNonRetryableFailure()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-teams").Returns(client);

        var sink = new TeamsAlertDeliverySink(
            httpClientFactory,
            Options.Create(CreateOptionsWithTeams(AlertTestFixtures.HostnameWebhookBaseUrl + "/webhook/xxx")),
            destinationGuard: AlertTestFixtures.GuardResolvingTo("10.0.0.5"));

        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        httpClientFactory.DidNotReceive().CreateClient("alerts-teams");
    }

    [UnitTest]
    public async Task DeliverAsync_WithSuccessfulPost_ReturnsSuccess()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-teams").Returns(client);

        var sink = new TeamsAlertDeliverySink(httpClientFactory, Options.Create(CreateOptionsWithTeams()));
        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams),
            AlertTestFixtures.CreateAlertEvent());

        Assert.True(result.Succeeded);
        Assert.False(result.Retryable);
    }

    [UnitTest]
    public async Task DeliverAsync_WithServerError_ReturnsRetryableFailure()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.InternalServerError);
        using var client = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-teams").Returns(client);

        var sink = new TeamsAlertDeliverySink(httpClientFactory, Options.Create(CreateOptionsWithTeams()));
        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.True(result.Retryable);
    }

    [UnitTest]
    public async Task DeliverAsync_UsesCanonicalMessageCardProperties()
    {
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-teams").Returns(client);

        var sink = new TeamsAlertDeliverySink(httpClientFactory, Options.Create(CreateOptionsWithTeams()));

        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams),
            AlertTestFixtures.CreateAlertEvent());

        Assert.True(result.Succeeded);
        Assert.NotNull(handler.LastRequestBody);

        using var document = JsonDocument.Parse(handler.LastRequestBody);
        Assert.Equal("MessageCard", document.RootElement.GetProperty("@type").GetString());
        Assert.Equal("https://schema.org/extensions", document.RootElement.GetProperty("@context").GetString());
    }

    [UnitTest]
    public async Task DeliverAsync_WithOpsEvent_RendersOpsTitleAndSourceNotRuleFacts()
    {
        var handler = new CapturingHttpMessageHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-teams").Returns(client);

        var sink = new TeamsAlertDeliverySink(httpClientFactory, Options.Create(CreateOptionsWithTeams()));
        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams),
            AlertTestFixtures.CreateOpsAlertEvent());

        Assert.True(result.Succeeded);
        Assert.Contains("Deploy prod-web failed", handler.LastRequestBody, StringComparison.Ordinal);
        Assert.Contains("deploy-workflow", handler.LastRequestBody, StringComparison.Ordinal);
        Assert.Contains("op-9f3c", handler.LastRequestBody, StringComparison.Ordinal);
        Assert.Contains("Critical", handler.LastRequestBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Rule ID", handler.LastRequestBody, StringComparison.Ordinal);
    }

    [UnitTheory]
    [MemberData(nameof(AlertTestFixtures.EndpointRefusalStatusCodes), MemberType = typeof(AlertTestFixtures))]
    public Task DeliverAsync_MarksEndpointRefusalsAsRetryable(HttpStatusCode statusCode)
        => AlertTestFixtures.AssertRetryableFailureAsync("alerts-teams", statusCode, SendTeamsAsync);

    [UnitTheory]
    [MemberData(nameof(AlertTestFixtures.ClientRejectionStatusCodes), MemberType = typeof(AlertTestFixtures))]
    public Task DeliverAsync_MarksClientRejectionsAsNonRetryable(HttpStatusCode statusCode)
        => AlertTestFixtures.AssertNonRetryableFailureAsync("alerts-teams", statusCode, SendTeamsAsync);

    private static Task<AlertDeliveryResult> SendTeamsAsync(IHttpClientFactory factory)
        => new TeamsAlertDeliverySink(factory, Options.Create(CreateOptionsWithTeams()))
            .DeliverAsync(AlertTestFixtures.CreateDispatchItem(AlertChannelType.MicrosoftTeams), AlertTestFixtures.CreateAlertEvent());

    [UnitTest]
    public void ChannelType_ReturnsMicrosoftTeams()
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        var sink = new TeamsAlertDeliverySink(httpClientFactory, Options.Create(new AlertDeliveryOptions()));
        Assert.Equal(AlertChannelType.MicrosoftTeams, sink.ChannelType);
    }

    private sealed class CapturingHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;

        public CapturingHttpMessageHandler(HttpStatusCode statusCode)
        {
            _statusCode = statusCode;
        }

        public string LastRequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            // Ownership transfers to the HttpClient pipeline that invoked SendAsync;
            // it disposes the response after the caller finishes with it.
            return new HttpResponseMessage(_statusCode);
        }
    }
}
