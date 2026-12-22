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
        var context = new DatumContext([new Dimension { Name = StackNameDimension, Value = stackName }], timestamp);
        var data = new List<MetricDatum>(capacity: 8);

        if (snapshot.IsReady)
        {
            data.Add(CountDatum(HeartbeatMetricName, 1, context));
        }

        data.Add(CountDatum(ReadinessHealthyMetricName, snapshot.IsReady ? 1 : 0, context));
        data.Add(CountDatum(MigrationFailedMetricName, snapshot.MigrationFailed ? 1 : 0, context));
        data.Add(CountDatum(AlertDeliveryDegradedMetricName, snapshot.AlertDeliveryDegraded ? 1 : 0, context));
        data.Add(CountDatum(AlertDeliveryFailedCountMetricName, Math.Max(0, snapshot.AlertDeliveryFailedCount), context));

        if (snapshot.FailedJobsCount is { } failedJobs)
        {
            data.Add(CountDatum(FailedJobsCountMetricName, Math.Max(0, failedJobs), context));
        }

        if (snapshot.QueueBacklogDepth is { } backlogDepth)
        {
            data.Add(CountDatum(QueueBacklogDepthMetricName, Math.Max(0, backlogDepth), context));
        }

        if (snapshot.SelfCheckFailures is { } selfCheckFailures)
        {
            data.Add(CountDatum(SelfCheckFailuresMetricName, Math.Max(0, selfCheckFailures), context));
        }

        return data;
    }

    private sealed record DatumContext(List<Dimension> Dimensions, DateTime Timestamp);

    private static MetricDatum CountDatum(string metricName, double value, DatumContext context)
        => new()
        {
            MetricName = metricName,
            Dimensions = context.Dimensions,
            Value = value,
            Unit = StandardUnit.Count,
            Timestamp = context.Timestamp,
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
