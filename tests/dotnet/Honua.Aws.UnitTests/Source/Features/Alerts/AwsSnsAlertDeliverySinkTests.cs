// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AwsSnsAlertDeliverySinkTests
{
    private static AlertDeliveryOptions CreateOptionsWithSns(string topicArn = "arn:aws:sns:us-east-1:123456:test-topic") =>
        new()
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                AwsSns = new AwsSnsChannelOptions { TopicArn = topicArn }
            }
        };

    [UnitTest]
    public async Task DeliverAsync_WithNoTopicArnConfigured_ReturnsNonRetryableFailure()
    {
        var publisher = new FakeSnsPublisher();
        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(new AlertDeliveryOptions()), NullLogger<AwsSnsAlertDeliverySink>.Instance);

        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.Contains("not configured", result.Error, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task DeliverAsync_WithSuccessfulPublish_ReturnsSuccess()
    {
        var publisher = new FakeSnsPublisher
        {
            PublishAsyncHandler = static (_, _) => Task.FromResult(new SnsPublishResult(true, false, null))
        };

        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(CreateOptionsWithSns()), NullLogger<AwsSnsAlertDeliverySink>.Instance);
        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns),
            AlertTestFixtures.CreateAlertEvent());

        Assert.True(result.Succeeded);
        Assert.False(result.Retryable);
    }

    [UnitTest]
    public async Task DeliverAsync_WithServerError_ReturnsRetryableFailure()
    {
        var publisher = new FakeSnsPublisher
        {
            PublishAsyncHandler = static (_, _) => Task.FromResult(new SnsPublishResult(false, true, "SNS publish responded with 500."))
        };

        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(CreateOptionsWithSns()), NullLogger<AwsSnsAlertDeliverySink>.Instance);
        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.True(result.Retryable);
    }

    [UnitTest]
    public async Task DeliverAsync_WithAuthorizationError_ReturnsNonRetryableFailure()
    {
        var publisher = new FakeSnsPublisher
        {
            PublishAsyncHandler = static (_, _) => Task.FromResult(new SnsPublishResult(false, false, "SNS authorization failed: Access denied"))
        };

        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(CreateOptionsWithSns()), NullLogger<AwsSnsAlertDeliverySink>.Instance);
        var result = await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns),
            AlertTestFixtures.CreateAlertEvent());

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.Contains("authorization", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task DeliverAsync_WithDestinationOverride_UsesDispatchDestination()
    {
        var publisher = new FakeSnsPublisher();

        var overrideArn = "arn:aws:sns:us-east-1:123456:override-topic";
        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(
            CreateOptionsWithSns("arn:aws:sns:us-east-1:123456:default-topic")), NullLogger<AwsSnsAlertDeliverySink>.Instance);

        await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns, destination: overrideArn),
            AlertTestFixtures.CreateAlertEvent());

        Assert.Equal(overrideArn, publisher.LastTopicArn);
    }

    [UnitTest]
    public async Task DeliverAsync_IncludesMessageAttributes()
    {
        var publisher = new FakeSnsPublisher();

        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(CreateOptionsWithSns()), NullLogger<AwsSnsAlertDeliverySink>.Instance);
        await sink.DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns),
            AlertTestFixtures.CreateAlertEvent());

        Assert.NotNull(publisher.LastAttributes);
        Assert.True(publisher.LastAttributes.ContainsKey("X-Honua-Alert-Rule"));
        Assert.True(publisher.LastAttributes.ContainsKey("X-Honua-Alert-Event"));
        Assert.True(publisher.LastAttributes.ContainsKey("X-Honua-Trigger-Type"));
        Assert.True(publisher.LastAttributes.ContainsKey("X-Honua-Severity"));
    }

    [UnitTest]
    public async Task DeliverAsync_OpsNotice_SendsPlainTextToPeopleAndJsonToPrograms()
    {
        var publisher = new FakeSnsPublisher();
        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(CreateOptionsWithSns()), NullLogger<AwsSnsAlertDeliverySink>.Instance);
        var opsEvent = OpsLatencyNotice();

        await sink.DeliverAsync(AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns), opsEvent);

        var message = Assert.IsType<SnsMessage>(publisher.LastMessage);
        Assert.Equal("json", message.MessageStructure);
        Assert.Equal("[Honua] maps.example.org - Warning: Admin requests are slow", message.Subject);
        using var perProtocol = JsonDocument.Parse(message.Message);
        var email = perProtocol.RootElement.GetProperty("email").GetString();
        Assert.Equal(email, perProtocol.RootElement.GetProperty("default").GetString());
        Assert.StartsWith("Honua at maps.example.org: Admin requests are slow", email, StringComparison.Ordinal);
        Assert.Contains("https://maps.example.org/console/operate/copilot#finding-latency", email, StringComparison.Ordinal);
        Assert.DoesNotContain("{", email, StringComparison.Ordinal);
        Assert.DoesNotContain("null", email, StringComparison.Ordinal);
        Assert.Equal(opsEvent.PayloadJson, perProtocol.RootElement.GetProperty("sqs").GetString());
        Assert.Equal(opsEvent.PayloadJson, perProtocol.RootElement.GetProperty("https").GetString());
    }

    [UnitTest]
    public async Task DeliverAsync_GisAlert_KeepsThePayloadAsTheMessage()
    {
        var publisher = new FakeSnsPublisher();
        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(CreateOptionsWithSns()), NullLogger<AwsSnsAlertDeliverySink>.Instance);
        var gisEvent = AlertTestFixtures.CreateAlertEvent();

        await sink.DeliverAsync(AlertTestFixtures.CreateDispatchItem(AlertChannelType.AwsSns), gisEvent);

        Assert.Null(publisher.LastMessage!.MessageStructure);
        Assert.Equal(gisEvent.PayloadJson, publisher.LastMessage.Message);
    }

    private static AlertEventEnvelope OpsLatencyNotice()
    {
        var payload = new OpsAlertPayload
        {
            Source = "ops-reminders",
            Severity = "Warning",
            Title = "Admin requests are slow",
            Body = "Over the last 15 minutes, 99% of Admin requests took up to 9 s (target under 5 s).",
            InstallName = "maps.example.org",
            OpenSince = new DateTimeOffset(2026, 12, 3, 22, 15, 0, TimeSpan.Zero),
            WhatToDo = "Open the finding, check its evidence and decide what to change.",
            ConsoleUrl = "https://maps.example.org/console/operate/copilot#finding-latency",
            ConsolePage = "the Findings page under Operate",
        };
        return AlertTestFixtures.CreateAlertEvent(severity: AlertSeverity.Warning) with
        {
            Source = AlertEventSources.Ops,
            TriggerType = AlertTriggerType.Threshold,
            PayloadJson = JsonSerializer.Serialize(payload, OpsNotificationJsonContext.Default.OpsAlertPayload),
        };
    }

    [UnitTest]
    public async Task CheckAsync_WithInvalidTopicArn_RefusesWithoutCallingAwsOrPublishing()
    {
        var publisher = new FakeSnsPublisher();
        var sink = new AwsSnsAlertDeliverySink(
            publisher,
            Options.Create(CreateOptionsWithSns("not-an-arn")),
            NullLogger<AwsSnsAlertDeliverySink>.Instance);

        var result = await sink.CheckAsync();

        Assert.Equal(AlertSinkCheckStatus.Misconfigured, result.Status);
        Assert.Equal(0, publisher.ProbeCallCount);
        Assert.Equal(0, publisher.PublishCallCount);
        Assert.DoesNotContain("not-an-arn", result.Summary, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task CheckAsync_WithValidTopicArn_ProbesWithoutPublishingTestAlert()
    {
        var publisher = new FakeSnsPublisher();
        var sink = new AwsSnsAlertDeliverySink(
            publisher,
            Options.Create(CreateOptionsWithSns()),
            NullLogger<AwsSnsAlertDeliverySink>.Instance);

        var result = await sink.CheckAsync();

        Assert.Equal(AlertSinkCheckStatus.Healthy, result.Status);
        Assert.Equal(1, publisher.ProbeCallCount);
        Assert.Equal(0, publisher.PublishCallCount);
    }

    [UnitTest]
    public void ChannelType_ReturnsAwsSns()
    {
        var publisher = new FakeSnsPublisher();
        var sink = new AwsSnsAlertDeliverySink(publisher, Options.Create(new AlertDeliveryOptions()), NullLogger<AwsSnsAlertDeliverySink>.Instance);
        Assert.Equal(AlertChannelType.AwsSns, sink.ChannelType);
    }
}
