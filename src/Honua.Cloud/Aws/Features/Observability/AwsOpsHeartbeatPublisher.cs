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
    public async Task PublishAsync(string stackName, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var dimensions = new List<Dimension> { new() { Name = "StackName", Value = stackName } };
        var metricData = new List<MetricDatum>
        {
            new()
            {
                MetricName = "Heartbeat",
                Dimensions = dimensions,
                Value = 1,
                Unit = StandardUnit.Count,
                Timestamp = now,
            },
        };

        if (alertDeliveryHealth is not null)
        {
            var alertHealth = alertDeliveryHealth.GetSnapshot();
            metricData.Add(BuildCountDatum("AlertDeliveryDegradedChannels", alertHealth.DegradedChannelCount, new HeartbeatStamp(dimensions, now)));
            metricData.Add(BuildCountDatum("AlertDeliveryUnhealthyChannels", alertHealth.UnhealthyChannelCount, new HeartbeatStamp(dimensions, now)));
            metricData.Add(BuildCountDatum("AlertDeliveryRecentFailures", alertHealth.RecentFailureCount, new HeartbeatStamp(dimensions, now)));
        }

        await client.PutMetricDataAsync(new PutMetricDataRequest
        {
            Namespace = "Honua/Operations",
            MetricData = metricData,
        }, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct HeartbeatStamp(List<Dimension> Dimensions, DateTime Timestamp);

    private static MetricDatum BuildCountDatum(string metricName, double value, HeartbeatStamp stamp)
        => new()
        {
            MetricName = metricName,
            Dimensions = stamp.Dimensions,
            Value = value,
            Unit = StandardUnit.Count,
            Timestamp = stamp.Timestamp,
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
