// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

#if !HONUA_EXCLUDE_AWS
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsHeartbeatPublisherTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_HealthyService_SendsOnlyTheStackHeartbeatMetric()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("test-stack", CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.Namespace.Should().Be("Honua/Operations");
        var metric = observed.MetricData.Should().ContainSingle().Subject;
        metric.MetricName.Should().Be("Heartbeat");
        metric.Value.Should().Be(1);
        var dimension = metric.Dimensions.Should().ContainSingle().Subject;
        dimension.Name.Should().Be("StackName");
        dimension.Value.Should().Be("test-stack");
        await client.Received(1).PutMetricDataAsync(Arg.Any<PutMetricDataRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_WithAlertDeliveryTracker_EmitsBoundedDegradedAndUnhealthyCounts()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));

        var tracker = new AlertDeliveryOutcomeTracker(windowSize: 10, unhealthyThreshold: 3);
        var now = new DateTimeOffset(2026, 12, 23, 4, 0, 0, TimeSpan.Zero);
        tracker.RecordFailure(AlertChannelType.AwsSns, now, "timeout");
        tracker.RecordFailure(AlertChannelType.AwsSqs, now, "500");
        tracker.RecordFailure(AlertChannelType.AwsSqs, now.AddSeconds(1), "500");
        tracker.RecordFailure(AlertChannelType.AwsSqs, now.AddSeconds(2), "500");
        tracker.RecordSuccess(AlertChannelType.Webhook, now);

        using var publisher = new AwsOpsHeartbeatPublisher(client, tracker);
        await publisher.PublishAsync("test-stack", CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.Namespace.Should().Be("Honua/Operations");
        var byName = observed.MetricData.ToDictionary(static m => m.MetricName, StringComparer.Ordinal);
        byName["Heartbeat"].Value.Should().Be(1);
        byName["AlertDeliveryDegradedChannels"].Value.Should().Be(1);
        byName["AlertDeliveryUnhealthyChannels"].Value.Should().Be(1);
        byName["AlertDeliveryRecentFailures"].Value.Should().Be(4);
        byName.Values.Should().AllSatisfy(metric =>
        {
            metric.Unit.Should().Be(StandardUnit.Count);
            var dim = metric.Dimensions.Should().ContainSingle().Subject;
            dim.Name.Should().Be("StackName");
            dim.Value.Should().Be("test-stack");
        });
    }
}
#endif
