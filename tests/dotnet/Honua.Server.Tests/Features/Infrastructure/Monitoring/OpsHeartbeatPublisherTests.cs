// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

#if !HONUA_EXCLUDE_AWS
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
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

        var now = TimeProvider.System.GetUtcNow();
        var tracker = new AlertDeliveryOutcomeTracker(TimeProvider.System, windowSize: 10, unhealthyThreshold: 3);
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

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_HealthyMetrics_EmitsAllEightBoundedMetricsWithStackDimensionOnly()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("prod-stack", new OpsHeartbeatHealthMetrics
        {
            ReadinessHealthy = true,
            MigrationFailed = false,
            AlertDeliveryDegraded = false,
            AlertDeliveryFailedCount = 0,
            FailedJobsCount = 0,
            QueueBacklogDepth = 3,
            SelfCheckFailures = 0,
        }, CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.Namespace.Should().Be("Honua/Operations");
        observed.MetricData.Should().HaveCount(8);
        observed.MetricData.ToDictionary(m => m.MetricName, m => m.Value).Should().BeEquivalentTo(
            new Dictionary<string, double>
            {
                ["Heartbeat"] = 1,
                ["ReadinessHealthy"] = 1,
                ["MigrationFailed"] = 0,
                ["AlertDeliveryDegraded"] = 0,
                ["AlertDeliveryFailedCount"] = 0,
                ["FailedJobsCount"] = 0,
                ["QueueBacklogDepth"] = 3,
                ["SelfCheckFailures"] = 0,
            });
        observed.MetricData.Should().OnlyContain(m =>
            m.Unit == StandardUnit.Count
            && m.Dimensions.Count == 1
            && m.Dimensions[0].Name == "StackName"
            && m.Dimensions[0].Value == "prod-stack");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_DegradedStates_OmitsHeartbeatAndReportsFailureValues()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("prod-stack", new OpsHeartbeatHealthMetrics
        {
            ReadinessHealthy = false,
            MigrationFailed = true,
            AlertDeliveryDegraded = true,
            AlertDeliveryFailedCount = 4,
            FailedJobsCount = 2,
            QueueBacklogDepth = 31,
            SelfCheckFailures = 1,
        }, CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.MetricData.Should().NotContain(m => m.MetricName == "Heartbeat");
        observed.MetricData.ToDictionary(m => m.MetricName, m => m.Value).Should().BeEquivalentTo(
            new Dictionary<string, double>
            {
                ["ReadinessHealthy"] = 0,
                ["MigrationFailed"] = 1,
                ["AlertDeliveryDegraded"] = 1,
                ["AlertDeliveryFailedCount"] = 4,
                ["FailedJobsCount"] = 2,
                ["QueueBacklogDepth"] = 31,
                ["SelfCheckFailures"] = 1,
            });
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_UnavailableOptionalMetrics_OmitsUnpopulatedDatums()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("prod-stack", new OpsHeartbeatHealthMetrics
        {
            ReadinessHealthy = true,
            MigrationFailed = null,
            AlertDeliveryDegraded = null,
            AlertDeliveryFailedCount = null,
            FailedJobsCount = null,
            QueueBacklogDepth = null,
            SelfCheckFailures = null,
        }, CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.MetricData.Select(m => m.MetricName).Should().BeEquivalentTo(["Heartbeat", "ReadinessHealthy"]);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_ReadinessNotReported_SendsNeitherHeartbeatNorReadiness()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("test-stack", new OpsHeartbeatHealthMetrics { MigrationFailed = true }, CancellationToken.None);

        observed!.MetricData.Should().ContainSingle().Which.MetricName.Should().Be("MigrationFailed");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_NotReadyReplicaBesideAReadyOne_SendsItsOwnAlertDeliveries()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        var tracker = new AlertDeliveryOutcomeTracker(TimeProvider.System, unhealthyThreshold: 1);
        tracker.RecordFailure(AlertChannelType.AwsSns, TimeProvider.System.GetUtcNow(), "503");
        using var publisher = new AwsOpsHeartbeatPublisher(client, tracker);
        await using var replica = new OpsHeartbeatReplica(Substitute.For<IExecutionJobStore>(), publisher) { IsReady = false };

        await replica.PublishAsync("test-stack");

        observed!.MetricData.ToDictionary(static metric => metric.MetricName, static metric => metric.Value)
            .Should().Contain("AlertDeliveryUnhealthyChannels", 1)
            .And.NotContainKeys("ReadinessHealthy", "Heartbeat", "MigrationFailed");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_TaskNotReadyBesideReadyReplica_SendsTaskNotReadyWithoutReadinessOrHeartbeat()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("test-stack", new OpsHeartbeatHealthMetrics { TaskNotReady = true }, CancellationToken.None);

        observed.Should().NotBeNull();
        var metric = observed!.MetricData.Should().ContainSingle().Subject;
        metric.MetricName.Should().Be("TaskNotReady");
        metric.Value.Should().Be(1);
        metric.Unit.Should().Be(StandardUnit.Count);
        var dimension = metric.Dimensions.Should().ContainSingle().Subject;
        dimension.Name.Should().Be("StackName");
        dimension.Value.Should().Be("test-stack");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_NothingToReport_SendsNothing()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("test-stack", new OpsHeartbeatHealthMetrics(), CancellationToken.None);

        await client.DidNotReceiveWithAnyArgs().PutMetricDataAsync(default!, default);
    }
}
#endif
