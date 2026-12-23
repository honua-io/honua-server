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
    private const string MetricNamespace = "Honua/Operations";
    private const int MaxDatumsPerRequest = 8;

    public async Task PublishAsync(string stackName, CancellationToken cancellationToken)
    {
        var timestamp = DateTime.UtcNow;
        var dimensions = BuildDimensions(stackName);
        await SendAsync([CreateHeartbeatDatum(dimensions, timestamp)], cancellationToken).ConfigureAwait(false);
    }

    public async Task PublishAsync(
        string stackName,
        OpsHeartbeatHealthMetrics metrics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metrics);

        var timestamp = DateTime.UtcNow;
        var dimensions = BuildDimensions(stackName);
        var envelope = new MetricEnvelope(BuildDimensions(stackName), DateTime.UtcNow);
        var datums = new List<MetricDatum>(MaxDatumsPerRequest);
        AppendReadinessDatums(datums, metrics, envelope);
        AppendAlertDatums(datums, metrics, envelope);
        AppendJobDatums(datums, metrics, envelope);
        AppendSelfCheckDatum(datums, metrics, envelope);

        await SendAsync(datums, cancellationToken).ConfigureAwait(false);
    }

    private static void AppendReadinessDatums(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.ReadinessHealthy)
        {
            datums.Add(CreateHeartbeatDatum(envelope.Dimensions, envelope.Timestamp));
        }

        datums.Add(new MetricDatum
        {
            MetricName = "ReadinessHealthy",
            Dimensions = envelope.Dimensions,
            Value = metrics.ReadinessHealthy ? 1 : 0,
            Unit = StandardUnit.Count,
            Timestamp = envelope.Timestamp,
        });

        if (metrics.MigrationFailed is { } migrationFailed)
        {
            datums.Add(new MetricDatum
            {
                MetricName = "MigrationFailed",
                Dimensions = envelope.Dimensions,
                Value = migrationFailed ? 1 : 0,
                Unit = StandardUnit.Count,
                Timestamp = envelope.Timestamp,
            });
        }
    }

    private static void AppendAlertDatums(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.AlertDeliveryDegraded is { } alertDeliveryDegraded)
        {
            datums.Add(new MetricDatum
            {
                MetricName = "AlertDeliveryDegraded",
                Dimensions = envelope.Dimensions,
                Value = alertDeliveryDegraded ? 1 : 0,
                Unit = StandardUnit.Count,
                Timestamp = envelope.Timestamp,
            });
        }

        if (metrics.AlertDeliveryFailedCount is { } alertDeliveryFailedCount)
        {
            datums.Add(new MetricDatum
            {
                MetricName = "AlertDeliveryFailedCount",
                Dimensions = envelope.Dimensions,
                Value = Math.Max(0, alertDeliveryFailedCount),
                Unit = StandardUnit.Count,
                Timestamp = envelope.Timestamp,
            });
        }
    }

    private static void AppendJobDatums(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.FailedJobsCount is { } failedJobsCount)
        {
            datums.Add(new MetricDatum
            {
                MetricName = "FailedJobsCount",
                Dimensions = envelope.Dimensions,
                Value = Math.Max(0, failedJobsCount),
                Unit = StandardUnit.Count,
                Timestamp = envelope.Timestamp,
            });
        }

        if (metrics.QueueBacklogDepth is { } queueBacklogDepth)
        {
            datums.Add(new MetricDatum
            {
                MetricName = "QueueBacklogDepth",
                Dimensions = envelope.Dimensions,
                Value = Math.Max(0, queueBacklogDepth),
                Unit = StandardUnit.Count,
                Timestamp = envelope.Timestamp,
            });
        }
    }

    private static void AppendSelfCheckDatum(
        List<MetricDatum> datums,
        OpsHeartbeatHealthMetrics metrics,
        MetricEnvelope envelope)
    {
        if (metrics.SelfCheckFailures is { } selfCheckFailures)
        {
            datums.Add(new MetricDatum
            {
                MetricName = "SelfCheckFailures",
                Dimensions = envelope.Dimensions,
                Value = Math.Max(0, selfCheckFailures),
                Unit = StandardUnit.Count,
                Timestamp = envelope.Timestamp,
            });
        }
    }

    private readonly record struct MetricEnvelope(List<Dimension> Dimensions, DateTime Timestamp);

    private Task<PutMetricDataResponse> SendAsync(List<MetricDatum> metricData, CancellationToken cancellationToken)
        => client.PutMetricDataAsync(new PutMetricDataRequest
        {
            Namespace = MetricNamespace,
            MetricData = metricData,
        }, cancellationToken);

    private static List<Dimension> BuildDimensions(string stackName)
        => [new Dimension { Name = "StackName", Value = stackName }];

    private static MetricDatum CreateHeartbeatDatum(List<Dimension> dimensions, DateTime timestamp)
        => new()
        {
            MetricName = "Heartbeat",
            Dimensions = dimensions,
            Value = 1,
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
