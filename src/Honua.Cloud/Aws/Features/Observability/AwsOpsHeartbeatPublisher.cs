// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Monitoring;

internal sealed class AwsOpsHeartbeatPublisher(
    IAmazonCloudWatch client,
    IAlertDeliveryHealthTracker? alertDeliveryHealth = null) : IOpsHeartbeatPublisher, IDisposable
{
    private const string MetricNamespace = "Honua/Operations";
    private const int MaxDatumsPerRequest = 12;

    public async Task PublishAsync(string stackName, CancellationToken cancellationToken)
    {
        var envelope = new MetricEnvelope(BuildDimensions(stackName), DateTime.UtcNow);
        var datums = new List<MetricDatum>(4) { CreateHeartbeatDatum(envelope.Dimensions, envelope.Timestamp) };
        AppendAlertDeliveryTrackerDatums(datums, envelope);

        await SendAsync(datums, cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishAsync(
        string stackName,
        OpsHeartbeatHealthMetrics metrics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        var envelope = new MetricEnvelope(BuildDimensions(stackName), DateTime.UtcNow);
        var datums = new List<MetricDatum>(MaxDatumsPerRequest);
        AppendReadinessDatums(datums, metrics, envelope);
        AppendAlertDatums(datums, metrics, envelope);
        AppendAlertDeliveryTrackerDatums(datums, envelope);
        AppendJobDatums(datums, metrics, envelope);
        AppendSelfCheckDatum(datums, metrics, envelope);

        await SendAsync(datums, cancellationToken).ConfigureAwait(false);
    }

    private void AppendAlertDeliveryTrackerDatums(List<MetricDatum> datums, MetricEnvelope envelope)
    {
        if (alertDeliveryHealth is null)
        {
            return;
        }

        var snapshot = alertDeliveryHealth.GetSnapshot();
        datums.Add(BuildCountDatum("AlertDeliveryDegradedChannels", snapshot.DegradedChannelCount, envelope));
        datums.Add(BuildCountDatum("AlertDeliveryUnhealthyChannels", snapshot.UnhealthyChannelCount, envelope));
        datums.Add(BuildCountDatum("AlertDeliveryRecentFailures", snapshot.RecentFailureCount, envelope));
    }

    private static void AppendReadinessDatums(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.ReadinessHealthy is { } readinessHealthy)
        {
            if (readinessHealthy)
            {
                datums.Add(CreateHeartbeatDatum(envelope.Dimensions, envelope.Timestamp));
            }

            datums.Add(BuildCountDatum("ReadinessHealthy", readinessHealthy ? 1 : 0, envelope));
        }

        if (metrics.MigrationFailed is { } migrationFailed)
        {
            datums.Add(BuildCountDatum("MigrationFailed", migrationFailed ? 1 : 0, envelope));
        }

        if (metrics.TaskNotReady is { } taskNotReady)
        {
            datums.Add(BuildCountDatum("TaskNotReady", taskNotReady ? 1 : 0, envelope));
        }
    }

    private static void AppendAlertDatums(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.AlertDeliveryDegraded is { } alertDeliveryDegraded)
        {
            datums.Add(BuildCountDatum("AlertDeliveryDegraded", alertDeliveryDegraded ? 1 : 0, envelope));
        }

        if (metrics.AlertDeliveryFailedCount is { } alertDeliveryFailedCount)
        {
            datums.Add(BuildCountDatum("AlertDeliveryFailedCount", Math.Max(0, alertDeliveryFailedCount), envelope));
        }
    }

    private static void AppendJobDatums(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.FailedJobsCount is { } failedJobsCount)
        {
            datums.Add(BuildCountDatum("FailedJobsCount", Math.Max(0, failedJobsCount), envelope));
        }

        if (metrics.QueueBacklogDepth is { } queueBacklogDepth)
        {
            datums.Add(BuildCountDatum("QueueBacklogDepth", Math.Max(0, queueBacklogDepth), envelope));
        }
    }

    private static void AppendSelfCheckDatum(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.SelfCheckFailures is { } selfCheckFailures)
        {
            datums.Add(BuildCountDatum("SelfCheckFailures", Math.Max(0, selfCheckFailures), envelope));
        }
    }

    private readonly record struct MetricEnvelope(List<Dimension> Dimensions, DateTime Timestamp);

    private Task SendAsync(List<MetricDatum> metricData, CancellationToken cancellationToken)
        => metricData.Count == 0
            ? Task.CompletedTask
            : client.PutMetricDataAsync(new PutMetricDataRequest
            {
                Namespace = MetricNamespace,
                MetricData = metricData,
            }, cancellationToken);

    private static List<Dimension> BuildDimensions(string stackName)
        => [new Dimension { Name = "StackName", Value = stackName }];

    private static MetricDatum CreateHeartbeatDatum(List<Dimension> dimensions, DateTime timestamp)
        => BuildCountDatum("Heartbeat", 1, new MetricEnvelope(dimensions, timestamp));

    private static MetricDatum BuildCountDatum(string metricName, double value, MetricEnvelope envelope)
        => new()
        {
            MetricName = metricName,
            Dimensions = envelope.Dimensions,
            Value = value,
            Unit = StandardUnit.Count,
            Timestamp = envelope.Timestamp,
        };

    public void Dispose() => client.Dispose();

    internal static void Register(IServiceCollection services, string? region)
    {
        services.AddSingleton<IOpsHeartbeatPublisher>(provider =>
        {
            var config = new AmazonCloudWatchConfig { Timeout = TimeSpan.FromSeconds(10), MaxErrorRetry = 0 };
            if (!string.IsNullOrWhiteSpace(region))
            {
                config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
            }

            return new AwsOpsHeartbeatPublisher(
                new AmazonCloudWatchClient(config),
                provider.GetService<IAlertDeliveryHealthTracker>());
        });
    }
}
