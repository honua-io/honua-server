// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Azure.Messaging.EventGrid;
using Honua.Core.Features.Alerts.Domain;
using Honua.Alerts;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AzureEventGridAlertDeliverySinkTests
{
    [UnitTest]
    public async Task DeliverAsync_WithNoEndpointConfigured_ReturnsNonRetryableFailure()
    {
        // EventGridPublisherClient cannot be mocked (no interface), so we test the
        // configuration guard path which does not require a real client.
        var client = CreateDummyClient();
        var sink = new AzureEventGridAlertDeliverySink(
            client,
            Options.Create(new AlertDeliveryOptions()),
            NullLogger<AzureEventGridAlertDeliverySink>.Instance);

        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.AzureEventGrid),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.Contains("not configured", result.Error, StringComparison.Ordinal);
    }

    [UnitTest]
    public void IsRetryableStatus_ClassifiesTransientAndPermanentStatuses()
    {
        Assert.True(AzureEventGridAlertDeliverySink.IsRetryableStatus(0));
        Assert.True(AzureEventGridAlertDeliverySink.IsRetryableStatus(408));
        Assert.True(AzureEventGridAlertDeliverySink.IsRetryableStatus(429));
        Assert.True(AzureEventGridAlertDeliverySink.IsRetryableStatus(500));
        Assert.True(AzureEventGridAlertDeliverySink.IsRetryableStatus(503));
        Assert.False(AzureEventGridAlertDeliverySink.IsRetryableStatus(400));
        Assert.False(AzureEventGridAlertDeliverySink.IsRetryableStatus(401));
        Assert.False(AzureEventGridAlertDeliverySink.IsRetryableStatus(403));
        Assert.False(AzureEventGridAlertDeliverySink.IsRetryableStatus(404));
        Assert.False(AzureEventGridAlertDeliverySink.IsRetryableStatus(413));
    }

    [UnitTest]
    public void ClassifyFailure_PermanentRequestFailedException_ReturnsNonRetryable()
    {
        var result = AzureEventGridAlertDeliverySink.ClassifyFailure(new global::Azure.RequestFailedException(413, "too large"));

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.DoesNotContain("too large", result.Error ?? string.Empty, StringComparison.Ordinal);
    }

    [UnitTest]
    public void ChannelType_ReturnsAzureEventGrid()
    {
        var client = CreateDummyClient();
        var sink = new AzureEventGridAlertDeliverySink(
            client,
            Options.Create(new AlertDeliveryOptions()),
            NullLogger<AzureEventGridAlertDeliverySink>.Instance);

        Assert.Equal(AlertChannelType.AzureEventGrid, sink.ChannelType);
    }

    private static EventGridPublisherClient CreateDummyClient()
    {
        return new EventGridPublisherClient(
            new Uri("https://dummy.eventgrid.azure.net/api/events"),
            new global::Azure.AzureKeyCredential("dummykey"));
    }
}
