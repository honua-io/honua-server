// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using Amazon;
using Amazon.ECS;
using Amazon.ECS.Model;
using Amazon.ElasticLoadBalancingV2;
using Amazon.ElasticLoadBalancingV2.Model;
using Amazon.Runtime;
using Honua.Cloud.Aws.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ServiceDefaults;
using AlbAction = Amazon.ElasticLoadBalancingV2.Model.Action;

namespace Honua.ControlPlane;

internal sealed record AwsAlbTargetGroupWeight
{
    public required string TargetGroupArn { get; init; }

    public int Weight { get; init; }
}

internal sealed record AwsAlbListenerRuleState
{
    public required string ListenerRuleArn { get; init; }

    public IReadOnlyList<AwsAlbTargetGroupWeight> TargetGroupWeights { get; init; } =
        Array.Empty<AwsAlbTargetGroupWeight>();
}

internal sealed record AwsAlbWeightSummary
{
    public int CanaryShare { get; init; }

    public int StableShare { get; init; }

    public int Sum { get; init; }

    public bool HasUnexpectedTargets { get; init; }

    public bool IsNormalized => Sum == 100 && !HasUnexpectedTargets;

    // Weights are relative, so any positive stable weight carries all traffic when the canary weight is zero.
    private bool AllTrafficIsOnStable => CanaryShare == 0 && StableShare > 0 && !HasUnexpectedTargets;

    public bool MatchesExpectedShare(int expectedCanaryShare)
        => expectedCanaryShare == 0
            ? AllTrafficIsOnStable
            : IsNormalized
                && CanaryShare == expectedCanaryShare
                && StableShare == 100 - expectedCanaryShare;
}

internal sealed record AwsEcsDeploymentConvergence
{
    public bool IsConverged { get; init; }

    public string Reason { get; init; } = string.Empty;

    public string? PrimaryTaskDefinitionArn { get; init; }
}

internal sealed record AwsEcsServiceState
{
    public required string ServiceName { get; init; }

    public string? TaskDefinitionArn { get; init; }

    public int RunningCount { get; init; }

    public int DesiredCount { get; init; }

    public int PendingCount { get; init; }

    public string? Status { get; init; }

    public IReadOnlyList<AwsEcsDeploymentState> Deployments { get; init; } =
        Array.Empty<AwsEcsDeploymentState>();
}

// Aggregate running counts can look healthy while an old ACTIVE deployment is still serving the previous task definition.
internal sealed record AwsEcsDeploymentState
{
    public DateTimeOffset? CreatedAt { get; init; }

    public string? DeploymentId { get; init; }

    public string? Status { get; init; }

    public string? TaskDefinitionArn { get; init; }

    public string? RolloutState { get; init; }

    public string? RolloutStateReason { get; init; }

    public int RunningCount { get; init; }

    public int DesiredCount { get; init; }

    public int PendingCount { get; init; }
}

internal sealed record AwsAlbTargetHealth
{
    public string? TargetId { get; init; }

    public int? Port { get; init; }

    public string? State { get; init; }
}

internal sealed record AwsAlbTargetHealthState
{
    public IReadOnlyList<AwsAlbTargetHealth> Targets { get; init; } = Array.Empty<AwsAlbTargetHealth>();

    public int HealthyCount => Targets.Count(target => HasState(target, "healthy"));

    public int RegisteredCount => Targets.Count;

    // A replacement task's target stays "initial" until its first health checks pass, while the task it
    // replaces drains; neither has failed a check, so the shortfall is not yet evidence for rollback.
    public bool IsReplacingTargets =>
        HealthyCount > 0 &&
        Targets.Any(target => HasState(target, "initial")) &&
        Targets.All(target => HasState(target, "healthy") || HasState(target, "initial") || HasState(target, "draining"));

    private static bool HasState(AwsAlbTargetHealth target, string state)
        => string.Equals(target.State, state, StringComparison.OrdinalIgnoreCase);
}

internal interface IAwsAlbClient
{
    Task<AwsAlbListenerRuleState> GetListenerRuleWeightsAsync(
        string ruleArn,
        string? region,
        CancellationToken cancellationToken = default);

    Task<AwsAlbListenerRuleState> UpdateListenerRuleWeightsAsync(
        string ruleArn,
        IReadOnlyList<AwsAlbTargetGroupWeight> weights,
        string? region,
        CancellationToken cancellationToken = default);

    Task<AwsAlbTargetHealthState> DescribeTargetHealthAsync(
        string targetGroupArn,
        string? region,
        CancellationToken cancellationToken = default);
}

internal interface IAwsEcsClient
{
    Task<AwsEcsServiceState> DescribeServiceAsync(
        string cluster,
        string serviceName,
        string? region,
        CancellationToken cancellationToken = default);

    System.Threading.Tasks.Task UpdateServiceTaskDefinitionAsync(
        string cluster,
        string serviceName,
        string taskDefinitionArn,
        string? region,
        CancellationToken cancellationToken = default);

    Task<TaskDefinition> DescribeTaskDefinitionAsync(
        string taskDefinition,
        string? region,
        CancellationToken cancellationToken = default)
        => System.Threading.Tasks.Task.FromException<TaskDefinition>(new NotSupportedException(
            "ECS task definition describe is not available on this client."));

    Task<string> RegisterTaskDefinitionAsync(
        RegisterTaskDefinitionRequest request,
        string? region,
        CancellationToken cancellationToken = default)
        => System.Threading.Tasks.Task.FromException<string>(new NotSupportedException(
            "ECS task definition registration is not available on this client."));

    Task<string> RunTaskAsync(
        string cluster,
        string taskDefinitionArn,
        IReadOnlyList<string> subnets,
        IReadOnlyList<string> securityGroups,
        string? region,
        CancellationToken cancellationToken = default)
        => System.Threading.Tasks.Task.FromException<string>(new NotSupportedException(
            "ECS RunTask is not available on this client."));

    Task<AwsEcsStoppedTask> DescribeStoppedTaskAsync(
        string cluster,
        string taskArn,
        string containerName,
        string? region,
        CancellationToken cancellationToken = default)
        => System.Threading.Tasks.Task.FromException<AwsEcsStoppedTask>(new NotSupportedException(
            "ECS task describe is not available on this client."));

    // The deployment that started the task, or null when ECS does not list the task yet.
    Task<string?> DescribeTaskDeploymentAsync(EcsTaskAddress task, CancellationToken cancellationToken = default)
        => System.Threading.Tasks.Task.FromException<string?>(new NotSupportedException(
            "ECS task describe is not available on this client."));
}

// The provider stop reason is omitted so an operator message cannot carry it.
internal sealed record AwsEcsStoppedTask
{
    public required string LastStatus { get; init; }

    public int? ExitCode { get; init; }
}
