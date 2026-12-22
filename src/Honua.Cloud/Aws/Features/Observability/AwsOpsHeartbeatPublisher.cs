// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Honua.Core.Features.Observability.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Monitoring;

internal sealed class AwsOpsHeartbeatPublisher(IAmazonCloudWatch client) : IOpsHeartbeatPublisher, IDisposable
{
    internal const string MetricNamespace = "Honua/Operations";
    internal const string StackNameDimension = "StackName";
    internal const string HeartbeatMetricName = "Heartbeat";
    internal const string ReadinessHealthyMetricName = "ReadinessHealthy";
    internal const string FailedJobsCountMetricName = "FailedJobsCount";
    internal const string QueueBacklogDepthMetricName = "QueueBacklogDepth";
    internal const string MigrationFailedMetricName = "MigrationFailed";
    internal const string SelfCheckFailuresMetricName = "SelfCheckFailures";
    internal const string AlertDeliveryDegradedMetricName = "AlertDeliveryDegraded";
    internal const string AlertDeliveryFailedCountMetricName = "AlertDeliveryFailedCount";

    public Task PublishAsync(string stackName, CancellationToken cancellationToken)
        => PublishAsync(stackName, OpsHeartbeatSnapshot.HealthyDefault, cancellationToken);

    public async Task PublishAsync(
        string stackName,
        OpsHeartbeatSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var timestamp = (snapshot.Timestamp ?? DateTimeOffset.UtcNow).UtcDateTime;

        await client.PutMetricDataAsync(new PutMetricDataRequest
        {
            Namespace = MetricNamespace,
            MetricData = BuildMetricData(stackName, snapshot, timestamp),
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static List<MetricDatum> BuildMetricData(
        string stackName,
        OpsHeartbeatSnapshot snapshot,
        DateTime timestamp)
    {
        var dimensions = new List<Dimension> { new() { Name = StackNameDimension, Value = stackName } };
        var data = new List<MetricDatum>(capacity: 8);

        if (snapshot.IsReady)
        {
            data.Add(CountDatum(HeartbeatMetricName, 1, dimensions, timestamp));
        }

        data.Add(CountDatum(ReadinessHealthyMetricName, snapshot.IsReady ? 1 : 0, dimensions, timestamp));
        data.Add(CountDatum(MigrationFailedMetricName, snapshot.MigrationFailed ? 1 : 0, dimensions, timestamp));
        data.Add(CountDatum(AlertDeliveryDegradedMetricName, snapshot.AlertDeliveryDegraded ? 1 : 0, dimensions, timestamp));
        data.Add(CountDatum(AlertDeliveryFailedCountMetricName, Math.Max(0, snapshot.AlertDeliveryFailedCount), dimensions, timestamp));

        if (snapshot.FailedJobsCount is { } failedJobs)
        {
            data.Add(CountDatum(FailedJobsCountMetricName, Math.Max(0, failedJobs), dimensions, timestamp));
        }

        if (snapshot.QueueBacklogDepth is { } backlogDepth)
        {
            data.Add(CountDatum(QueueBacklogDepthMetricName, Math.Max(0, backlogDepth), dimensions, timestamp));
        }

        if (snapshot.SelfCheckFailures is { } selfCheckFailures)
        {
            data.Add(CountDatum(SelfCheckFailuresMetricName, Math.Max(0, selfCheckFailures), dimensions, timestamp));
        }

        return data;
    }

    private static MetricDatum CountDatum(
        string metricName,
        double value,
        List<Dimension> dimensions,
        DateTime timestamp)
        => new()
        {
            MetricName = metricName,
            Dimensions = dimensions,
            Value = value,
            Unit = StandardUnit.Count,
            Timestamp = timestamp,
        };

    public void Dispose() => client.Dispose();

    internal static void Register(IServiceCollection services, string? region)
    {
        services.AddSingleton<IOpsHeartbeatPublisher>(_ =>
        {
            var config = new AmazonCloudWatchConfig { Timeout = TimeSpan.FromSeconds(10), MaxErrorRetry = 0 };
            if (!string.IsNullOrWhiteSpace(region))
            {
                config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
            }

            return new AwsOpsHeartbeatPublisher(new AmazonCloudWatchClient(config));
        });
    }
}
