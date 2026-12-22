// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

#if !HONUA_EXCLUDE_AWS
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using FluentAssertions;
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
    public async Task PublishAsync_HealthySnapshot_SendsHeartbeatAndHealthMetrics()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        var snapshot = new OpsHeartbeatSnapshot
        {
            IsReady = true,
            FailedJobsCount = 0,
            QueueBacklogDepth = 3,
            MigrationFailed = false,
            SelfCheckFailures = 0,
            AlertDeliveryDegraded = false,
            AlertDeliveryFailedCount = 0,
            Timestamp = new DateTimeOffset(2026, 12, 22, 5, 0, 0, TimeSpan.Zero),
        };

        await publisher.PublishAsync("test-stack", snapshot, CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.Namespace.Should().Be("Honua/Operations");
        observed.MetricData.Should().HaveCount(8);
        AssertSingleStackDimensionAndCountUnit(observed.MetricData, "test-stack");

        var byName = observed.MetricData.ToDictionary(static m => m.MetricName, static m => m.Value);
        byName["Heartbeat"].Should().Be(1);
        byName["ReadinessHealthy"].Should().Be(1);
        byName["FailedJobsCount"].Should().Be(0);
        byName["QueueBacklogDepth"].Should().Be(3);
        byName["MigrationFailed"].Should().Be(0);
        byName["SelfCheckFailures"].Should().Be(0);
        byName["AlertDeliveryDegraded"].Should().Be(0);
        byName["AlertDeliveryFailedCount"].Should().Be(0);
        await client.Received(1).PutMetricDataAsync(Arg.Any<PutMetricDataRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_DegradedSnapshot_OmitsHeartbeatAndEmitsHealthSignals()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        var snapshot = new OpsHeartbeatSnapshot
        {
            IsReady = false,
            FailedJobsCount = 2,
            QueueBacklogDepth = 15,
            MigrationFailed = true,
            SelfCheckFailures = 1,
            AlertDeliveryDegraded = true,
            AlertDeliveryFailedCount = 4,
            Timestamp = new DateTimeOffset(2026, 12, 22, 5, 1, 0, TimeSpan.Zero),
        };

        await publisher.PublishAsync("test-stack", snapshot, CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.Namespace.Should().Be("Honua/Operations");
        observed.MetricData.Should().HaveCount(7);
        AssertSingleStackDimensionAndCountUnit(observed.MetricData, "test-stack");

        var byName = observed.MetricData.ToDictionary(static m => m.MetricName, static m => m.Value);
        byName.Should().NotContainKey("Heartbeat");
        byName["ReadinessHealthy"].Should().Be(0);
        byName["FailedJobsCount"].Should().Be(2);
        byName["QueueBacklogDepth"].Should().Be(15);
        byName["MigrationFailed"].Should().Be(1);
        byName["SelfCheckFailures"].Should().Be(1);
        byName["AlertDeliveryDegraded"].Should().Be(1);
        byName["AlertDeliveryFailedCount"].Should().Be(4);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_UnsampledOptionalMetrics_AreOmittedInsteadOfZero()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("test-stack", new OpsHeartbeatSnapshot { IsReady = false }, CancellationToken.None);

        observed.Should().NotBeNull();
        var names = observed!.MetricData.Select(static m => m.MetricName).ToArray();
        names.Should().BeEquivalentTo(
            "ReadinessHealthy",
            "MigrationFailed",
            "AlertDeliveryDegraded",
            "AlertDeliveryFailedCount");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PublishAsync_DefaultOverload_EmitsHeartbeatAndHealthyDefaults()
    {
        var client = Substitute.For<IAmazonCloudWatch>();
        PutMetricDataRequest? observed = null;
        client.PutMetricDataAsync(Arg.Do<PutMetricDataRequest>(request => observed = request), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new PutMetricDataResponse()));
        using var publisher = new AwsOpsHeartbeatPublisher(client);

        await publisher.PublishAsync("test-stack", CancellationToken.None);

        observed.Should().NotBeNull();
        observed!.Namespace.Should().Be("Honua/Operations");
        var byName = observed.MetricData.ToDictionary(static m => m.MetricName, static m => m.Value);
        byName["Heartbeat"].Should().Be(1);
        byName["ReadinessHealthy"].Should().Be(1);
        byName["MigrationFailed"].Should().Be(0);
        byName["AlertDeliveryDegraded"].Should().Be(0);
        byName["AlertDeliveryFailedCount"].Should().Be(0);
        AssertSingleStackDimensionAndCountUnit(observed.MetricData, "test-stack");
    }

    private static void AssertSingleStackDimensionAndCountUnit(
        IEnumerable<MetricDatum> metrics,
        string expectedStack)
    {
        foreach (var metric in metrics)
        {
            metric.Unit.Should().Be(StandardUnit.Count);
            var dimension = metric.Dimensions.Should().ContainSingle().Subject;
            dimension.Name.Should().Be("StackName");
            dimension.Value.Should().Be(expectedStack);
        }
    }
}
#endif
