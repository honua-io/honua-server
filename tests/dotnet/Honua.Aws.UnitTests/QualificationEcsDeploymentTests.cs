// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Amazon;
using Amazon.ECS;
using Amazon.Runtime;
using Honua.Aws.Features.ControlPlane;
using Honua.TestKit.Attributes;
using DescribeTasksRequest = Amazon.ECS.Model.DescribeTasksRequest;
using DescribeTasksResponse = Amazon.ECS.Model.DescribeTasksResponse;
using EcsTask = Amazon.ECS.Model.Task;

namespace Honua.Aws.UnitTests;

public sealed class QualificationEcsDeploymentTests
{
    private const string MetadataEndpoint = "http://169.254.170.2/v4/container";
    private const string ClusterArn = "arn:aws:ecs:us-east-1:123456789012:cluster/gate";
    private const string TaskArn = "arn:aws:ecs:us-east-1:123456789012:task/gate/0123456789abcdef0123456789abcdef";

    [UnitTest]
    public async Task ReadAsync_RetriesUntilTaskReportsDeployment()
    {
        using var handler = new TaskMetadataHandler();
        using var metadata = new HttpClient(handler, disposeHandler: false);
        using var cancellation = new CancellationTokenSource();
        const string deployment = "ecs-svc/123456789";
        var responses = new Queue<DescribeTasksResponse>(
        [
            new() { Tasks = [] },
            new() { Tasks = [new EcsTask { TaskArn = TaskArn }] },
            new() { Tasks = [new EcsTask { TaskArn = TaskArn, StartedBy = deployment }] }
        ]);

        using var client = new FakeEcsClient((request, token) =>
        {
            Assert.Equal(ClusterArn, request.Cluster);
            Assert.Equal(TaskArn, Assert.Single(request.Tasks));
            Assert.Equal(cancellation.Token, token);
            return Task.FromResult(responses.Dequeue());
        });

        var result = await QualificationEcsDeployment.ReadDeploymentAsync(MetadataEndpoint, metadata, client, cancellation.Token);

        Assert.Equal(deployment, result);
        Assert.Empty(responses);
    }

    [UnitTest]
    public async Task ReadAsync_CancellationStopsWaitingForTaskVisibility()
    {
        using var handler = new TaskMetadataHandler();
        using var metadata = new HttpClient(handler, disposeHandler: false);
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;

        using var client = new FakeEcsClient((_, token) =>
        {
            attempts++;
            Assert.Equal(1, attempts);
            Assert.Equal(cancellation.Token, token);
            cancellation.Cancel();
            return Task.FromResult(new DescribeTasksResponse { Tasks = [] });
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            QualificationEcsDeployment.ReadDeploymentAsync(MetadataEndpoint, metadata, client, cancellation.Token));

        Assert.Equal(1, attempts);
    }

    private sealed class FakeEcsClient(
        Func<DescribeTasksRequest, CancellationToken, Task<DescribeTasksResponse>> describeTasks)
        : AmazonECSClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override Task<DescribeTasksResponse> DescribeTasksAsync(
            DescribeTasksRequest request, CancellationToken cancellationToken) =>
            describeTasks(request, cancellationToken);
    }

    private sealed class TaskMetadataHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(new Uri(MetadataEndpoint + "/task"), request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"Cluster":"{{ClusterArn}}","TaskARN":"{{TaskArn}}"}""")
            });
        }
    }
}
