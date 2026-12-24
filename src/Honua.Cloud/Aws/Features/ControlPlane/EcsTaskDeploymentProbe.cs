// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.ControlPlane;

internal sealed class EcsTaskDeploymentProbe(IEcsServingTask servingTask, IAwsEcsClient ecs) : ITaskDeploymentProbe
{
    private string? _ownDeployment;

    public async Task<TaskDeploymentState> ReadAsync(CancellationToken cancellationToken)
    {
        if (await servingTask.GetAddressAsync(cancellationToken).ConfigureAwait(false) is not { ServiceName: { } serviceName } task)
        {
            return TaskDeploymentState.Unknown;
        }

        _ownDeployment ??= await ecs.DescribeTaskDeploymentAsync(
            task.ClusterArn, task.TaskArn, task.Region, cancellationToken).ConfigureAwait(false);
        if (_ownDeployment is null)
        {
            return TaskDeploymentState.Unknown;
        }

        var service = await ecs.DescribeServiceAsync(
            task.ClusterArn, serviceName, task.Region, cancellationToken).ConfigureAwait(false);
        return Compare(_ownDeployment, service);
    }

    // A failed replacement, or one with no task running yet, takes no work: this task must keep the queue moving.
    private static TaskDeploymentState Compare(string ownDeployment, AwsEcsServiceState service)
    {
        if (service.Deployments.SingleOrDefault(deployment => deployment.Status == "PRIMARY") is not { } primary)
        {
            return TaskDeploymentState.Unknown;
        }

        return primary.DeploymentId == ownDeployment || primary.RolloutState == "FAILED" || primary.RunningCount == 0
            ? TaskDeploymentState.Current
            : TaskDeploymentState.Superseded;
    }
}

internal static class EcsTaskDeploymentServiceCollectionExtensions
{
    internal static IServiceCollection AddEcsTaskDeploymentProbe(this IServiceCollection services)
    {
        services.TryAddSingleton<IAwsEcsClient, AwsSdkEcsClient>();
        services.TryAddSingleton<IEcsServingTask, EcsServingTask>();
        services.TryAddSingleton<ITaskDeploymentProbe, EcsTaskDeploymentProbe>();
        return services;
    }
}
