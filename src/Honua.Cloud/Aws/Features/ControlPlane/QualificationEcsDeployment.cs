// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Amazon.ECS;
using DescribeTasksRequest = Amazon.ECS.Model.DescribeTasksRequest;
using DescribeTasksResponse = Amazon.ECS.Model.DescribeTasksResponse;

namespace Honua.Aws.Features.ControlPlane;

internal sealed class QualificationEcsDeployment(
    HttpClient metadata,
    Func<DescribeTasksRequest, CancellationToken, Task<DescribeTasksResponse>> describeTasks)
{
    private static readonly TimeSpan DiscoveryRetryDelay = TimeSpan.FromMilliseconds(150);
    private static readonly HttpClient _metadata = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });

    public static async Task<string> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = new AmazonECSClient();
        var discovery = new QualificationEcsDeployment(
            _metadata,
            (request, token) => client.DescribeTasksAsync(request, token));
        return await discovery.ReadDeploymentAsync(
            Environment.GetEnvironmentVariable("ECS_CONTAINER_METADATA_URI_V4"),
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<string> ReadDeploymentAsync(
        string? endpoint,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(endpoint + "/task", UriKind.Absolute, out var taskEndpoint)
            || taskEndpoint.Scheme != Uri.UriSchemeHttp
            || taskEndpoint.Host != "169.254.170.2"
            || !taskEndpoint.IsDefaultPort
            || taskEndpoint.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("The ECS task metadata endpoint is unavailable.");
        }

        using var stream = await metadata.GetStreamAsync(taskEndpoint, cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var cluster = document.RootElement.GetProperty("Cluster").GetString();
        var task = document.RootElement.GetProperty("TaskARN").GetString();
        if (string.IsNullOrWhiteSpace(cluster) || string.IsNullOrWhiteSpace(task))
        {
            throw new InvalidOperationException("ECS task metadata has no cluster or task ARN.");
        }

        var request = new DescribeTasksRequest { Cluster = cluster, Tasks = [task] };
        // A starting task can be briefly absent from the eventually consistent ECS API.
        while (true)
        {
            var response = await describeTasks(request, cancellationToken).ConfigureAwait(false);
            var deployment = response.Tasks?.SingleOrDefault()?.StartedBy;
            if (!string.IsNullOrWhiteSpace(deployment))
            {
                return deployment;
            }

            await Task.Delay(DiscoveryRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }
}
