// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.ECS;
using Honua.ControlPlane;
using DescribeTasksRequest = Amazon.ECS.Model.DescribeTasksRequest;

namespace Honua.Aws.Features.ControlPlane;

internal static class QualificationEcsDeployment
{
    private static readonly TimeSpan DiscoveryRetryDelay = TimeSpan.FromMilliseconds(150);

    public static async Task<string> ReadAsync(CancellationToken cancellationToken)
    {
        var address = await EcsServingTask.ReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The ECS task metadata is unavailable.");

        using var client = new AmazonECSClient();
        var request = new DescribeTasksRequest { Cluster = address.ClusterArn, Tasks = [address.TaskArn] };
        // A starting task can be briefly absent from the eventually consistent ECS API.
        while (true)
        {
            var response = await client.DescribeTasksAsync(request, cancellationToken).ConfigureAwait(false);
            var deployment = response.Tasks?.SingleOrDefault()?.StartedBy;
            if (!string.IsNullOrWhiteSpace(deployment))
            {
                return deployment;
            }

            await Task.Delay(DiscoveryRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }
}
