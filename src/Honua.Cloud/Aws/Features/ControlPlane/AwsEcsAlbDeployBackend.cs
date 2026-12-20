// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using Amazon;
using Amazon.ECS;
using Amazon.ECS.Model;
using Amazon.ElasticLoadBalancingV2;
using Amazon.ElasticLoadBalancingV2.Model;
using Amazon.Runtime;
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

    public bool MatchesExpectedShare(int expectedCanaryShare)
        => IsNormalized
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
}

// The provider stop reason is omitted so an operator message cannot carry it.
internal sealed record AwsEcsStoppedTask
{
    public required string LastStatus { get; init; }

    public int? ExitCode { get; init; }
}

internal sealed class AwsSdkAlbClient : IAwsAlbClient, IDisposable
{
    // AWS SDK clients are thread-safe and meant to be reused for the process lifetime. This client
    // is a singleton, but its construction varies by region, so cache one ELBv2 client per resolved
    // region rather than building (and discarding) one per call.
    private readonly ConcurrentDictionary<string, AmazonElasticLoadBalancingV2Client> _clients =
        new(StringComparer.Ordinal);

    public async Task<AwsAlbListenerRuleState> GetListenerRuleWeightsAsync(
        string ruleArn,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        var response = await client.DescribeRulesAsync(
                new DescribeRulesRequest
                {
                    RuleArns = [ruleArn]
                },
                cancellationToken)
            .ConfigureAwait(false);

        var rule = response.Rules?.FirstOrDefault()
            ?? throw new AmazonElasticLoadBalancingV2Exception($"Listener rule '{ruleArn}' was not found.");
        return MapRule(rule);
    }

    public async Task<AwsAlbListenerRuleState> UpdateListenerRuleWeightsAsync(
        string ruleArn,
        IReadOnlyList<AwsAlbTargetGroupWeight> weights,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);

        // Read the existing rule first so ModifyRule can preserve the forward
        // action's TargetGroupStickinessConfig, action ordering, and any sibling
        // action types (for example authenticate-cognito chained before forward).
        // ModifyRule replaces the entire Actions array, so a blind rebuild would
        // silently drop those settings — the runbook contract is to mutate weights
        // on the existing rule, not to recreate it.
        var describeResponse = await client.DescribeRulesAsync(
                new DescribeRulesRequest { RuleArns = [ruleArn] },
                cancellationToken)
            .ConfigureAwait(false);
        var existingRule = describeResponse.Rules?.FirstOrDefault()
            ?? throw new AmazonElasticLoadBalancingV2Exception($"Listener rule '{ruleArn}' was not found.");

        var existingActions = (IReadOnlyList<AlbAction>?)existingRule.Actions ?? Array.Empty<AlbAction>();
        var updatedActions = AwsAlbActionMutator.RebuildActionsWithUpdatedWeights(existingActions, weights, ruleArn);

        var response = await client.ModifyRuleAsync(
                new ModifyRuleRequest
                {
                    RuleArn = ruleArn,
                    Actions = [.. updatedActions]
                },
                cancellationToken)
            .ConfigureAwait(false);

        var rule = response.Rules?.FirstOrDefault()
            ?? throw new AmazonElasticLoadBalancingV2Exception($"ModifyRule did not return a rule body for '{ruleArn}'.");
        return MapRule(rule);
    }

    public async Task<AwsAlbTargetHealthState> DescribeTargetHealthAsync(
        string targetGroupArn,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        var response = await client.DescribeTargetHealthAsync(
                new DescribeTargetHealthRequest
                {
                    TargetGroupArn = targetGroupArn
                },
                cancellationToken)
            .ConfigureAwait(false);

        var targets = new List<AwsAlbTargetHealth>();
        if (response.TargetHealthDescriptions != null)
        {
            foreach (var description in response.TargetHealthDescriptions)
            {
                targets.Add(new AwsAlbTargetHealth
                {
                    TargetId = description.Target?.Id,
                    Port = description.Target?.Port,
                    State = description.TargetHealth?.State?.Value
                });
            }
        }

        return new AwsAlbTargetHealthState { Targets = targets };
    }

    private AmazonElasticLoadBalancingV2Client GetClient(string? region)
    {
        var key = string.IsNullOrWhiteSpace(region) ? string.Empty : region;
        return _clients.GetOrAdd(key, static k => string.IsNullOrEmpty(k)
            ? new AmazonElasticLoadBalancingV2Client()
            : new AmazonElasticLoadBalancingV2Client(RegionEndpoint.GetBySystemName(k)));
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }

    private static AwsAlbListenerRuleState MapRule(Rule rule)
    {
        var weights = new List<AwsAlbTargetGroupWeight>();
        var forward = rule.Actions?.FirstOrDefault(action => action.Type == ActionTypeEnum.Forward);
        var tuples = forward?.ForwardConfig?.TargetGroups;
        if (tuples != null)
        {
            foreach (var tuple in tuples)
            {
                if (string.IsNullOrWhiteSpace(tuple.TargetGroupArn))
                {
                    continue;
                }

                weights.Add(new AwsAlbTargetGroupWeight
                {
                    TargetGroupArn = tuple.TargetGroupArn,
                    Weight = tuple.Weight ?? 0
                });
            }
        }

        return new AwsAlbListenerRuleState
        {
            ListenerRuleArn = rule.RuleArn ?? string.Empty,
            TargetGroupWeights = weights
        };
    }
}

internal static class AwsAlbActionMutator
{
    public static List<AlbAction> RebuildActionsWithUpdatedWeights(
        IReadOnlyList<AlbAction> existingActions,
        IReadOnlyList<AwsAlbTargetGroupWeight> newWeights,
        string ruleArn)
    {
        var existingForward = existingActions.FirstOrDefault(action => action.Type == ActionTypeEnum.Forward)
            ?? throw new AmazonElasticLoadBalancingV2Exception(
                $"Listener rule '{ruleArn}' has no forward action; weighted traffic shifting requires an existing forward action.");

        var updatedForward = new AlbAction
        {
            Type = ActionTypeEnum.Forward,
            Order = existingForward.Order,
            ForwardConfig = new ForwardActionConfig
            {
                TargetGroups = newWeights
                    .Select(weight => new TargetGroupTuple
                    {
                        TargetGroupArn = weight.TargetGroupArn,
                        Weight = weight.Weight
                    })
                    .ToList(),
                TargetGroupStickinessConfig = existingForward.ForwardConfig?.TargetGroupStickinessConfig
            }
        };

        var result = new List<AlbAction>(existingActions.Count);
        var replaced = false;
        foreach (var action in existingActions)
        {
            if (!replaced && action.Type == ActionTypeEnum.Forward)
            {
                result.Add(updatedForward);
                replaced = true;
            }
            else
            {
                result.Add(action);
            }
        }

        return result;
    }
}

internal sealed partial class AwsSdkEcsClient : IAwsEcsClient, IDisposable
{
    // AWS SDK clients are thread-safe and meant to be reused for the process lifetime. This client
    // is a singleton, but its construction varies by region, so cache one AmazonECSClient per
    // resolved region rather than building (and discarding) one per call.
    private readonly ConcurrentDictionary<string, AmazonECSClient> _clients =
        new(StringComparer.Ordinal);

    public async Task<AwsEcsServiceState> DescribeServiceAsync(
        string cluster,
        string serviceName,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        var response = await client.DescribeServicesAsync(
                new DescribeServicesRequest
                {
                    Cluster = cluster,
                    Services = [serviceName]
                },
                cancellationToken)
            .ConfigureAwait(false);

        var service = response.Services?.FirstOrDefault()
            ?? throw new AmazonECSException($"ECS service '{serviceName}' was not found in cluster '{cluster}'.");

        var deployments = new List<AwsEcsDeploymentState>();
        if (service.Deployments != null)
        {
            foreach (var deployment in service.Deployments)
            {
                deployments.Add(new AwsEcsDeploymentState
                {
                    DeploymentId = deployment.Id,
                    CreatedAt = deployment.CreatedAt,
                    Status = deployment.Status,
                    TaskDefinitionArn = deployment.TaskDefinition,
                    RolloutState = deployment.RolloutState?.Value,
                    RolloutStateReason = deployment.RolloutStateReason,
                    RunningCount = deployment.RunningCount ?? 0,
                    DesiredCount = deployment.DesiredCount ?? 0,
                    PendingCount = deployment.PendingCount ?? 0
                });
            }
        }

        return new AwsEcsServiceState
        {
            ServiceName = service.ServiceName ?? serviceName,
            TaskDefinitionArn = service.TaskDefinition,
            RunningCount = service.RunningCount ?? 0,
            DesiredCount = service.DesiredCount ?? 0,
            PendingCount = service.PendingCount ?? 0,
            Status = service.Status,
            Deployments = deployments
        };
    }

    public async System.Threading.Tasks.Task UpdateServiceTaskDefinitionAsync(
        string cluster,
        string serviceName,
        string taskDefinitionArn,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        await client.UpdateServiceAsync(
                new UpdateServiceRequest
                {
                    Cluster = cluster,
                    Service = serviceName,
                    TaskDefinition = taskDefinitionArn
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private AmazonECSClient GetClient(string? region)
    {
        var key = string.IsNullOrWhiteSpace(region) ? string.Empty : region;
        return _clients.GetOrAdd(key, static k => string.IsNullOrEmpty(k)
            ? new AmazonECSClient()
            : new AmazonECSClient(RegionEndpoint.GetBySystemName(k)));
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }
}

internal sealed record AwsEcsAlbDeployClients(
    IAwsAlbClient Alb,
    IAwsEcsClient Ecs,
    IRollbackDataPlaneProbe? DataPlaneProbe = null);

internal sealed partial class AwsEcsAlbDeployBackend(
    AwsEcsAlbDeployClients clients,
    ILogger<AwsEcsAlbDeployBackend> logger,
    IAwsDeploymentAlarmAdmission? alarmAdmission = null) : IDeployBackend, ICheckpointedDeployBackend
{
    private IAwsDeploymentAlarmAdmission? AlarmAdmission { get; } = alarmAdmission;
    private IAwsAlbClient AlbClient => clients.Alb;
    private IAwsEcsClient EcsClient => clients.Ecs;
    private IRollbackDataPlaneProbe? DataPlaneProbe => clients.DataPlaneProbe;

    internal const string AdapterBackendName = "honua-aws-ecs-alb";

    public string BackendName => AdapterBackendName;

    public DeployTargetKind TargetKind => DeployTargetKind.AwsEcs;

    public Task<DeployBackendCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
        => System.Threading.Tasks.Task.FromResult(new DeployBackendCapabilities
        {
            SupportsRollback = true,
            SupportsCancellation = false,
            SupportsTrafficShifting = true,
            RequiresOutOfBandMigrations = true,
            SupportsProgressPolling = true,
            SupportsRevisionPinning = true
        });

    public async Task<DeployPlan> PlanAsync(DeployOperationSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        var blockingReasons = new List<string>();
        var warnings = new List<string>();
        var target = ResolveTarget(spec);

        if (string.IsNullOrWhiteSpace(spec.TargetId))
        {
            blockingReasons.Add("A target ID is required.");
        }

        if (string.IsNullOrWhiteSpace(spec.DesiredRevision))
        {
            blockingReasons.Add("A desired task definition ARN is required for AWS ECS/ALB deploy workflows.");
        }

        if (string.IsNullOrWhiteSpace(target.Cluster))
        {
            blockingReasons.Add("AWS ECS/ALB deploy workflows require aws.ecs.cluster.");
        }

        if (string.IsNullOrWhiteSpace(target.CanaryService))
        {
            blockingReasons.Add("AWS ECS/ALB deploy workflows require aws.ecs.canary_service.");
        }

        var singleServiceImageRollout = ReleaseImageDigest.IsImmutable(spec.DesiredRevision) &&
            IsSingleServiceRollingMode(spec, target);

        if (!singleServiceImageRollout)
        {
            if (string.IsNullOrWhiteSpace(target.ListenerRuleArn))
            {
                blockingReasons.Add("AWS ECS/ALB deploy workflows require aws.alb.listener_rule_arn.");
            }

            if (string.IsNullOrWhiteSpace(target.CanaryTargetGroupArn))
            {
                blockingReasons.Add("AWS ECS/ALB deploy workflows require aws.alb.canary_target_group_arn.");
            }

            if (string.IsNullOrWhiteSpace(target.StableTargetGroupArn))
            {
                blockingReasons.Add("AWS ECS/ALB deploy workflows require aws.alb.stable_target_group_arn.");
            }
        }

        if (string.IsNullOrWhiteSpace(spec.ArtifactReference))
        {
            warnings.Add("No artifact reference is configured for this target.");
        }

        if (!TryResolveCanaryWeightPercentage(spec.Parameters, out var canaryWeight, out var canaryError))
        {
            blockingReasons.Add(canaryError ?? "AWS ECS/ALB canary weight is invalid.");
        }
        else if (canaryWeight.HasValue &&
            (!spec.Parameters.TryGetValue("telemetry.connection", out var telemetryConnection) ||
             string.IsNullOrWhiteSpace(telemetryConnection)))
        {
            blockingReasons.Add("AWS ECS/ALB canary traffic shifting requires telemetry.connection so the rollout can be promoted or rolled back automatically.");
        }

        AppendRevisionFormatPlan(spec, blockingReasons);
        AppendImageConvergencePlan(spec, blockingReasons, warnings);

        var alarmReason = AlarmAdmission is null ? null :
            await AlarmAdmission.GetBlockingReasonAsync(spec.TargetId, cancellationToken).ConfigureAwait(false);
        if (alarmReason is not null)
        {
            // Admission is checked again at execution; transient alarm state must not become a persisted blocker.
            warnings.Add(alarmReason);
        }

        return new DeployPlan
        {
            IsReadyToSubmit = blockingReasons.Count == 0 && alarmReason is null && !spec.RequiresApproval,
            RequiresApproval = spec.RequiresApproval,
            RequiresOutOfBandMigrations = spec.RequiresOutOfBandMigrations,
            BlockingReasons = blockingReasons,
            Warnings = warnings
        };
    }

    public async Task<DeploySubmissionResult> StartAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var spec = operation.Deploy ?? throw new InvalidOperationException("Deploy workflow operation is missing deploy metadata.");
        cancellationToken.ThrowIfCancellationRequested();

        var target = ResolveTarget(spec);
        var singleServiceImageRollout = ReleaseImageDigest.IsImmutable(spec.DesiredRevision) &&
            IsSingleServiceRollingMode(spec, target);
        EnsureValidTarget(target, requireAlbRouting: !singleServiceImageRollout);
        await EnsureAlarmAdmissionAsync(spec, cancellationToken).ConfigureAwait(false);
        if (RequiresCheckpoint(operation))
        {
            if (spec.CanaryRamp is { IsValid: true, CurrentStepIndex: > 0 } &&
                spec.TrafficExposedAt is not null &&
                ReleaseImageDigest.IsEcsTaskDefinitionArn(operation.ProviderOperationId))
            {
                return await AdvanceCheckpointedCanaryAsync(operation, spec, target, cancellationToken).ConfigureAwait(false);
            }

            return new DeploySubmissionResult
            {
                Status = WorkflowOperationStatus.Submitted,
                Message = ICheckpointedDeployBackend.PendingPhase
            };
        }

        _ = TryResolveCanaryWeightPercentage(spec.Parameters, out var canaryWeight, out _);

        using var activity = StartActivity(ControlPlaneTelemetry.Activities.BackendStart, operation, target);

        // Captured before the ALB weight shift so the failure path can restore the
        // listener rule to its pre-deploy split. Null until the snapshot succeeds;
        // a restore is only attempted once we actually mutated the rule.
        AwsAlbListenerRuleState? originalRuleState = null;
        var albWeightsShifted = false;

        try
        {
            var appliedTaskDefinition = spec.DesiredRevision;
            var imageConvergence = ReleaseImageDigest.IsImmutable(spec.DesiredRevision);
            if (imageConvergence)
            {
                var prepared = await PrepareReleaseImageAsync(operation, spec, target, cancellationToken)
                    .ConfigureAwait(false);
                if (prepared.Failure is not null)
                {
                    return prepared.Failure;
                }

                appliedTaskDefinition = prepared.TaskDefinitionArn!;
            }

            var canaryServiceState = await EcsClient.DescribeServiceAsync(
                    target.Cluster!,
                    target.CanaryService!,
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);
            var observedTaskDefinition = canaryServiceState.TaskDefinitionArn;
            if (!imageConvergence && !IsAllowedServiceRevision(appliedTaskDefinition, observedTaskDefinition))
            {
                Log.RevisionOutsideServiceFamily(logger, operation.OperationId, spec.TargetId);
                return new DeploySubmissionResult
                {
                    Status = WorkflowOperationStatus.Failed,
                    Message = RevisionOutsideServiceFamilyMessage
                };
            }

            // Snapshot the existing listener-rule weights before mutating them so a
            // mid-deploy failure (most importantly the ECS update below) can restore
            // the rule to the share it carried on entry rather than leaving traffic
            // pinned to a target group backed by a half-migrated task set.
            originalRuleState = await AlbClient.GetListenerRuleWeightsAsync(
                    target.ListenerRuleArn!,
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);

            // Write ALB weights first so the listener rule reflects the desired
            // canary share before the ECS service starts rolling to the new task
            // definition. This prevents the canary service from briefly receiving
            // whatever share the rule currently carries if the prior rollout left
            // the rule in a non-zero canary state, and ensures that if the ALB
            // call fails the ECS service has not yet been mutated.
            var canaryShare = canaryWeight ?? 100;
            var stableShare = 100 - canaryShare;
            await AlbClient.UpdateListenerRuleWeightsAsync(
                    target.ListenerRuleArn!,
                    BuildWeights(target.CanaryTargetGroupArn!, canaryShare, target.StableTargetGroupArn!, stableShare),
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);
            albWeightsShifted = true;

            await EcsClient.UpdateServiceTaskDefinitionAsync(
                    target.Cluster!,
                    target.CanaryService!,
                    appliedTaskDefinition,
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);

            if (imageConvergence)
            {
                var steady = await AwaitReleaseImageSteadyAsync(
                        operation,
                        spec,
                        target,
                        appliedTaskDefinition,
                        observedTaskDefinition,
                        canaryWeight,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (steady.Status == WorkflowOperationStatus.Failed && albWeightsShifted && originalRuleState is not null)
                {
                    await RestoreAlbWeightsAsync(operation, spec, target, originalRuleState, cancellationToken)
                        .ConfigureAwait(false);
                }

                Log.OperationSubmitted(logger, operation.OperationId, spec.TargetId, target.Cluster!, target.CanaryService!, appliedTaskDefinition);
                return steady;
            }

            Log.OperationSubmitted(logger, operation.OperationId, spec.TargetId, target.Cluster!, target.CanaryService!, spec.DesiredRevision);
            return new DeploySubmissionResult
            {
                Status = WorkflowOperationStatus.Submitted,
                ProviderOperationId = $"{target.Cluster}:{target.CanaryService}",
                ObservedRevision = observedTaskDefinition,
                Message = canaryWeight.HasValue
                    ? $"ECS canary service '{target.CanaryService}' is routing {canaryShare}% of traffic to task definition '{spec.DesiredRevision}'."
                    : $"ECS canary service '{target.CanaryService}' is moving 100% of traffic to task definition '{spec.DesiredRevision}'."
            };
        }
        catch (Exception ex) when (IsAwsRuntimeException(ex))
        {
            // AWS SDK v4 flattens the exception hierarchy: AmazonServiceException
            // (the base for service-specific exceptions like AmazonECSException
            // and AmazonElasticLoadBalancingV2Exception) and AmazonClientException
            // (credential/profile/identity resolution and other SDK-side failures
            // that never reach AWS) both inherit from Exception directly. Catch
            // both so the durable ErrorMessage that DeployWorkflowService persists
            // never carries raw provider detail.
            Log.SubmissionFailed(logger, operation.OperationId, spec.TargetId, ex.Message);
            activity?.SetStatus(ActivityStatusCode.Error);

            // Compensate a non-atomic deploy: if the listener-rule weights were already
            // shifted before the failure (e.g. the ECS task-definition update threw),
            // restore the pre-deploy split so production traffic is not left pointed at a
            // target group backed only by the old/half-migrated task set. Best-effort —
            // the restore itself can fail, in which case we log and still return Failed.
            if (albWeightsShifted && originalRuleState is not null)
            {
                try
                {
                    await AlbClient.UpdateListenerRuleWeightsAsync(
                            target.ListenerRuleArn!,
                            originalRuleState.TargetGroupWeights,
                            target.Region,
                            cancellationToken)
                        .ConfigureAwait(false);
                    Log.AlbWeightsRestored(logger, operation.OperationId, spec.TargetId, target.ListenerRuleArn!);
                }
                catch (Exception restoreEx) when (IsAwsRuntimeException(restoreEx))
                {
                    Log.AlbWeightRestoreFailed(logger, operation.OperationId, spec.TargetId, restoreEx.Message);
                }
            }

            return SanitizedSubmissionFailure(ex);
        }
    }

    public async Task<DeployObservation> ObserveAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var spec = operation.Deploy ?? throw new InvalidOperationException("Deploy workflow operation is missing deploy metadata.");
        cancellationToken.ThrowIfCancellationRequested();

        var target = ResolveTarget(spec);

        using var activity = StartActivity(ControlPlaneTelemetry.Activities.BackendObserve, operation, target);

        try
        {
            var singleServiceImageRollout = ReleaseImageDigest.IsImmutable(spec.DesiredRevision) &&
                IsSingleServiceRollingMode(spec, target);
            EnsureValidTarget(target, requireAlbRouting: !singleServiceImageRollout);
            if (singleServiceImageRollout)
            {
                return await ObserveSingleServiceImageAsync(operation, spec, target, cancellationToken)
                    .ConfigureAwait(false);
            }

            _ = TryResolveCanaryWeightPercentage(spec.Parameters, out var desiredCanaryWeight, out _);
            if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && spec.CanaryRamp is { IsValid: true } ramp)
            {
                desiredCanaryWeight = ramp.CurrentStepWeight;
            }

            var ruleState = await AlbClient.GetListenerRuleWeightsAsync(
                    target.ListenerRuleArn!,
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);
            var serviceState = await EcsClient.DescribeServiceAsync(
                    target.Cluster!,
                    target.CanaryService!,
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);

            var albWeights = SummarizeAlbWeights(ruleState, target);
            Log.StateObserved(logger, target.CanaryService!, serviceState.RunningCount, serviceState.DesiredCount, albWeights.CanaryShare);

            if (operation.Status == WorkflowOperationStatus.RollbackRequested)
            {
                // Weights and a settled canary are routing convergence only. A warm canary
                // (pending == 0, tasks still running) is expected and is not the restored
                // revision. Terminal RolledBack requires the stable service's task definition,
                // stable target health, and a functional query — see CompleteEcsRollbackAsync.
                if (albWeights.MatchesExpectedShare(0) && IsCanaryDeploymentSettled(serviceState))
                {
                    return await CompleteEcsRollbackAsync(operation, spec, target, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && !albWeights.MatchesExpectedShare(0))
                {
                    await RestoreStableServiceWhenReadyAsync(operation, spec, target, cancellationToken).ConfigureAwait(false);
                }

                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = $"ECS/ALB rollout rollback is still settling canary service '{target.CanaryService}' (pending={serviceState.PendingCount}, canaryWeight={albWeights.CanaryShare}, stableWeight={albWeights.StableShare})."
                };
            }

            // Promotion or success requires the ECS PRIMARY deployment to actually be
            // running the requested task definition with no old ACTIVE deployment
            // still serving traffic. Aggregate service counts can satisfy
            // RunningCount >= DesiredCount while ECS is still draining a previous
            // deployment, so deployment-level state is the source of truth here.
            // A digest is not itself a task definition. Convergence compares the
            // registered ARN recorded when the rollout started.
            var desiredTaskDefinition = spec.DesiredRevision;
            if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision))
            {
                if (!ReleaseImageDigest.IsEcsTaskDefinitionArn(operation.ProviderOperationId))
                {
                    return new DeployObservation
                    {
                        Status = WorkflowOperationStatus.Reconciling,
                        ProviderOperationId = operation.ProviderOperationId,
                        ObservedRevision = serviceState.TaskDefinitionArn,
                        Message = "ECS image convergence is waiting for the registered task definition."
                    };
                }

                desiredTaskDefinition = operation.ProviderOperationId!;
                var primary = serviceState.Deployments.FirstOrDefault(deployment =>
                    string.Equals(deployment.Status, "PRIMARY", StringComparison.OrdinalIgnoreCase));
                if (string.Equals(primary?.RolloutState, "FAILED", StringComparison.OrdinalIgnoreCase))
                {
                    return new DeployObservation
                    {
                        Status = WorkflowOperationStatus.Reconciling,
                        ProviderOperationId = operation.ProviderOperationId,
                        ObservedRevision = primary?.TaskDefinitionArn ?? serviceState.TaskDefinitionArn,
                        RollbackRecommended = true,
                        Message = "ECS rollout failed before the service reached steady state; rollback is required."
                    };
                }
            }

            var convergence = EvaluateDeploymentConvergence(serviceState, desiredTaskDefinition);
            var primaryRevision = convergence.PrimaryTaskDefinitionArn ?? serviceState.TaskDefinitionArn;

            // ALB target-group weights are relative; the deploy controller writes
            // pairs that always sum to 100 with no other target groups. A rule that
            // does not normalize to that contract (e.g. canary=100/stable=100, a
            // third target group with non-zero weight, or partial weight drift)
            // cannot be treated as a stable rollout endpoint regardless of the
            // canary share, so PromotionRecommended and Succeeded both require
            // MatchesExpectedShare on the configured share.
            if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && !convergence.IsConverged &&
                operation.Deploy?.TrafficExposedAt is null)
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.Submitted,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = primaryRevision,
                    Message = "ECS candidate is converging before traffic shift."
                };
            }

            if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && convergence.IsConverged &&
                operation.Deploy?.TrafficExposedAt is null)
            {
                var health = await AlbClient.DescribeTargetHealthAsync(target.CanaryTargetGroupArn!, target.Region, cancellationToken).ConfigureAwait(false);
                if (serviceState.DesiredCount <= 0 || health.HealthyCount < serviceState.DesiredCount)
                {
                    return new DeployObservation
                    {
                        Status = WorkflowOperationStatus.Submitted,
                        ProviderOperationId = operation.ProviderOperationId,
                        Message = "ECS candidate is waiting for healthy load balancer targets."
                    };
                }

                if (albWeights.MatchesExpectedShare(0))
                {
                    return new DeployObservation
                    {
                        Status = WorkflowOperationStatus.Submitted,
                        ProviderOperationId = operation.ProviderOperationId,
                        PromotionRecommended = true,
                        Message = "ECS candidate is ready for the pre-cutover checks."
                    };
                }

                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.ManualInterventionRequired,
                    ProviderOperationId = operation.ProviderOperationId,
                    Message = "ECS traffic routing changed before cutover."
                };
            }

            if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) && operation.Deploy?.TrafficExposedAt is not null &&
                convergence.IsConverged && !albWeights.MatchesExpectedShare(0))
            {
                var health = await AlbClient.DescribeTargetHealthAsync(target.CanaryTargetGroupArn!, target.Region, cancellationToken).ConfigureAwait(false);
                if (serviceState.DesiredCount <= 0 || health.HealthyCount < serviceState.DesiredCount)
                {
                    return health.IsReplacingTargets
                        ? ReplacingTargetsObservation(operation, primaryRevision)
                        : new DeployObservation
                        {
                            Status = WorkflowOperationStatus.Reconciling,
                            ProviderOperationId = operation.ProviderOperationId,
                            RollbackRecommended = true,
                            Message = "ECS candidate load balancer targets are unhealthy; rollback is required."
                        };
                }
            }

            if (albWeights.MatchesExpectedShare(100) && convergence.IsConverged)
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.Succeeded,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = primaryRevision,
                    Message = $"ECS canary service '{target.CanaryService}' is serving 100% of traffic on task definition '{desiredTaskDefinition}'."
                };
            }

            if (desiredCanaryWeight.HasValue &&
                albWeights.MatchesExpectedShare(desiredCanaryWeight.Value) &&
                convergence.IsConverged)
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.Reconciling,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = primaryRevision,
                    PromotionRecommended = true,
                    Message = $"ECS canary service '{target.CanaryService}' is holding {albWeights.CanaryShare}% of traffic on task definition '{desiredTaskDefinition}' and is ready for promotion."
                };
            }

            if (!convergence.IsConverged)
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.Reconciling,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = primaryRevision,
                    Message = $"ECS canary service '{target.CanaryService}' is reconciling: {convergence.Reason} (canaryWeight={albWeights.CanaryShare}, stableWeight={albWeights.StableShare})."
                };
            }

            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                Message = $"ECS canary service '{target.CanaryService}' is converging on ALB weights (canaryWeight={albWeights.CanaryShare}, stableWeight={albWeights.StableShare}, sum={albWeights.Sum}{(albWeights.HasUnexpectedTargets ? ", unexpected target groups" : string.Empty)})."
            };
        }
        catch (Exception ex) when (IsAwsRuntimeException(ex))
        {
            Log.StateLookupFailed(logger, operation.OperationId, spec.TargetId, ex.Message);
            activity?.SetStatus(ActivityStatusCode.Error);
            if (IsTransientAwsException(ex))
            {
                return TransientRetryObservation(
                    operation,
                    "ECS/ALB state lookup encountered a transient AWS error. The reconciler will retry.");
            }

            return SanitizedFailure(operation, ex);
        }
    }

    private async Task<DeployObservation> ObserveSingleServiceImageAsync(
        WorkflowOperationRecord operation,
        DeployOperationSpec spec,
        AwsEcsAlbDeployTarget target,
        CancellationToken cancellationToken)
    {
        var serviceState = await EcsClient.DescribeServiceAsync(
                target.Cluster!,
                target.CanaryService!,
                target.Region,
                cancellationToken)
            .ConfigureAwait(false);

        if (operation.Status == WorkflowOperationStatus.RollbackRequested)
        {
            if (string.IsNullOrWhiteSpace(spec.CurrentRevision))
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.ManualInterventionRequired,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = "Rollback requires a previously observed task definition, but none was captured for this operation."
                };
            }

            if (!string.Equals(serviceState.TaskDefinitionArn, spec.CurrentRevision, StringComparison.Ordinal))
            {
                await RestoreStableServiceWhenReadyAsync(operation, spec, target, cancellationToken)
                    .ConfigureAwait(false);
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = $"ECS single-service rollback is reverting '{target.CanaryService}' to '{spec.CurrentRevision}'."
                };
            }

            var rollbackConvergence = EvaluateDeploymentConvergence(serviceState, spec.CurrentRevision);
            if (!rollbackConvergence.IsConverged)
            {
                return new DeployObservation
                {
                    Status = WorkflowOperationStatus.RollbackRequested,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = serviceState.TaskDefinitionArn,
                    Message = $"ECS single-service rollback is still settling '{target.CanaryService}': {rollbackConvergence.Reason}."
                };
            }

            return await CompleteSingleServiceRollbackAsync(operation, spec, target, serviceState, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!ReleaseImageDigest.IsEcsTaskDefinitionArn(operation.ProviderOperationId))
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = serviceState.TaskDefinitionArn,
                Message = "ECS image convergence is waiting for the registered task definition."
            };
        }

        var desiredTaskDefinition = operation.ProviderOperationId!;
        var primary = serviceState.Deployments.FirstOrDefault(deployment =>
            string.Equals(deployment.Status, "PRIMARY", StringComparison.OrdinalIgnoreCase));
        if (string.Equals(primary?.RolloutState, "FAILED", StringComparison.OrdinalIgnoreCase))
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primary?.TaskDefinitionArn ?? serviceState.TaskDefinitionArn,
                RollbackRecommended = true,
                Message = "ECS rollout failed before the service reached steady state; rollback is required."
            };
        }

        var convergence = EvaluateDeploymentConvergence(serviceState, desiredTaskDefinition);
        var primaryRevision = convergence.PrimaryTaskDefinitionArn ?? serviceState.TaskDefinitionArn;
        if (!convergence.IsConverged)
        {
            return new DeployObservation
            {
                Status = operation.Deploy?.TrafficExposedAt is null
                    ? WorkflowOperationStatus.Submitted
                    : WorkflowOperationStatus.Reconciling,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                Message = $"ECS service '{target.CanaryService}' is rolling to '{desiredTaskDefinition}': {convergence.Reason}."
            };
        }

        var healthy = serviceState.DesiredCount > 0 && serviceState.RunningCount >= serviceState.DesiredCount;
        var replacingTargets = false;
        var healthTargetGroupArn = target.CanaryTargetGroupArn ?? target.StableTargetGroupArn;
        if (healthy && !string.IsNullOrWhiteSpace(healthTargetGroupArn))
        {
            var health = await AlbClient.DescribeTargetHealthAsync(healthTargetGroupArn, target.Region, cancellationToken)
                .ConfigureAwait(false);
            healthy = health.HealthyCount >= serviceState.DesiredCount;
            replacingTargets = health.IsReplacingTargets;
        }

        if (!healthy && replacingTargets && operation.Deploy?.TrafficExposedAt is not null)
        {
            return ReplacingTargetsObservation(operation, primaryRevision);
        }

        if (!healthy)
        {
            return operation.Deploy?.TrafficExposedAt is null
                ? new DeployObservation
                {
                    Status = WorkflowOperationStatus.Submitted,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = primaryRevision,
                    Message = "ECS candidate is waiting for healthy service targets."
                }
                : new DeployObservation
                {
                    Status = WorkflowOperationStatus.Reconciling,
                    ProviderOperationId = operation.ProviderOperationId,
                    ObservedRevision = primaryRevision,
                    RollbackRecommended = true,
                    Message = "ECS service targets are unhealthy; rollback is required."
                };
        }

        if (operation.Deploy?.TrafficExposedAt is null)
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Submitted,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = primaryRevision,
                PromotionRecommended = true,
                Message = "ECS single-service candidate is steady and ready for observation."
            };
        }

        return new DeployObservation
        {
            Status = WorkflowOperationStatus.Succeeded,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = primaryRevision,
            Message = $"ECS service '{target.CanaryService}' is serving on task definition '{desiredTaskDefinition}'."
        };
    }

    private async Task<DeployObservation> CompleteSingleServiceRollbackAsync(
        WorkflowOperationRecord operation,
        DeployOperationSpec spec,
        AwsEcsAlbDeployTarget target,
        AwsEcsServiceState serviceState,
        CancellationToken cancellationToken)
    {
        var healthyCount = serviceState.RunningCount;
        var registeredCount = serviceState.DesiredCount;
        var healthTargetGroupArn = target.CanaryTargetGroupArn ?? target.StableTargetGroupArn;
        if (!string.IsNullOrWhiteSpace(healthTargetGroupArn))
        {
            var health = await AlbClient.DescribeTargetHealthAsync(healthTargetGroupArn, target.Region, cancellationToken)
                .ConfigureAwait(false);
            healthyCount = health.HealthyCount;
            registeredCount = health.RegisteredCount;
        }

        var functionalQuery = await RollbackDataPlaneCompletion.ProbeFunctionalQueryAsync(
                DataPlaneProbe,
                spec.Parameters,
                cancellationToken)
            .ConfigureAwait(false);
        var identityAuthoritative = !string.IsNullOrWhiteSpace(serviceState.TaskDefinitionArn);
        var identityProven = identityAuthoritative &&
            string.Equals(serviceState.TaskDefinitionArn, spec.CurrentRevision, StringComparison.Ordinal);
        var decision = RollbackDataPlaneCompletion.Evaluate(
            new RollbackDataPlaneEvidence
            {
                RoutingConverged = true,
                PriorRevisionIdentityProven = identityProven,
                ServingIdentityMismatched = identityAuthoritative && !identityProven,
                ServingRevision = serviceState.TaskDefinitionArn,
                HealthyEndpointCount = healthyCount,
                RegisteredEndpointCount = registeredCount,
                FunctionalQuery = functionalQuery,
                RollbackStartedAt = RollbackDataPlaneCompletion.ReadObservationStartedAt(spec.Parameters),
                Window = RollbackDataPlaneCompletion.ReadObservationWindow(spec.Parameters)
            },
            DateTimeOffset.UtcNow);
        return RollbackDataPlaneCompletion.ToDeployObservation(decision, operation.ProviderOperationId);
    }

    public async Task<DeployObservation> PromoteAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var spec = operation.Deploy ?? throw new InvalidOperationException("Deploy workflow operation is missing deploy metadata.");
        cancellationToken.ThrowIfCancellationRequested();

        var target = ResolveTarget(spec);
        var singleServiceImageRollout = ReleaseImageDigest.IsImmutable(spec.DesiredRevision) &&
            IsSingleServiceRollingMode(spec, target);
        EnsureValidTarget(target, requireAlbRouting: !singleServiceImageRollout);
        await EnsureAlarmAdmissionAsync(spec, cancellationToken).ConfigureAwait(false);

        using var activity = StartActivity(ControlPlaneTelemetry.Activities.BackendPromote, operation, target);

        if (RequiresCheckpoint(operation) && spec.TrafficExposedAt is null)
        {
            return await DeferOnTransientAwsErrorAsync(
                    () => ExposeCheckpointedCandidateAsync(operation, spec, target, cancellationToken), "ECS traffic exposure")
                .ConfigureAwait(false);
        }

        if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision) &&
            !ReleaseImageDigest.IsEcsTaskDefinitionArn(operation.ProviderOperationId))
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Failed,
                Message = "ECS image promotion requires the registered task definition."
            };
        }

        try
        {
            if (await RefusePromotionOutsideServiceFamilyAsync(operation, target, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            await EcsClient.UpdateServiceTaskDefinitionAsync(
                    target.Cluster!,
                    target.CanaryService!,
                    ReleaseImageDigest.IsImmutable(spec.DesiredRevision) ? operation.ProviderOperationId! : spec.DesiredRevision,
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!singleServiceImageRollout || HasDualTargetGroupRouting(target))
            {
                await AlbClient.UpdateListenerRuleWeightsAsync(
                        target.ListenerRuleArn!,
                        BuildWeights(target.CanaryTargetGroupArn!, 100, target.StableTargetGroupArn!, 0),
                        target.Region,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            Log.PromotionCompleted(logger, operation.OperationId, spec.TargetId, target.Cluster!, target.CanaryService!, spec.DesiredRevision);
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.Succeeded,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = spec.DesiredRevision,
                Message = $"ECS/ALB rollout promoted: canary target group is now serving 100% of traffic on task definition '{spec.DesiredRevision}'."
            };
        }
        catch (Exception ex) when (IsAwsRuntimeException(ex))
        {
            Log.StateLookupFailed(logger, operation.OperationId, spec.TargetId, ex.Message);
            activity?.SetStatus(ActivityStatusCode.Error);
            return SanitizedFailure(operation, ex);
        }
    }

    public async Task<DeployObservation> RollbackAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var spec = operation.Deploy ?? throw new InvalidOperationException("Deploy workflow operation is missing deploy metadata.");
        cancellationToken.ThrowIfCancellationRequested();

        var target = ResolveTarget(spec);
        var singleServiceImageRollout = ReleaseImageDigest.IsImmutable(spec.DesiredRevision) &&
            IsSingleServiceRollingMode(spec, target);
        EnsureValidTarget(target, requireAlbRouting: !singleServiceImageRollout);

        if (string.IsNullOrWhiteSpace(spec.CurrentRevision))
        {
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.ManualInterventionRequired,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = operation.ObservedState,
                Message = "Rollback requires a previously observed task definition, but none was captured for this operation."
            };
        }

        using var activity = StartActivity(ControlPlaneTelemetry.Activities.BackendRollback, operation, target);

        try
        {
            if (ReleaseImageDigest.IsImmutable(spec.DesiredRevision))
            {
                await RestoreStableServiceWhenReadyAsync(operation, spec, target, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await AlbClient.UpdateListenerRuleWeightsAsync(
                        target.ListenerRuleArn!,
                        BuildWeights(target.CanaryTargetGroupArn!, 0, target.StableTargetGroupArn!, 100),
                        target.Region,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            Log.RollbackRequested(logger, operation.OperationId, spec.TargetId, target.Cluster!, target.CanaryService!);
            return new DeployObservation
            {
                Status = WorkflowOperationStatus.RollbackRequested,
                ProviderOperationId = operation.ProviderOperationId,
                ObservedRevision = spec.CurrentRevision,
                Message = singleServiceImageRollout
                    ? $"ECS single-service rollout rollback requested: service '{target.CanaryService}' is reverting to task definition '{spec.CurrentRevision}'."
                    : $"ECS/ALB rollout rollback requested: stable target group is being shifted to 100% of traffic. Canary service '{target.CanaryService}' will settle on subsequent reconciliations."
            };
        }
        catch (Exception ex) when (IsAwsRuntimeException(ex))
        {
            Log.StateLookupFailed(logger, operation.OperationId, spec.TargetId, ex.Message);
            activity?.SetStatus(ActivityStatusCode.Error);
            if (IsTransientAwsException(ex))
            {
                return TransientRetryObservation(
                    operation,
                    "ECS/ALB rollback encountered a transient AWS error. The reconciler will retry.");
            }

            return SanitizedFailure(operation, ex);
        }
    }

    private async Task<DeployObservation> CompleteEcsRollbackAsync(
        WorkflowOperationRecord operation,
        DeployOperationSpec spec,
        AwsEcsAlbDeployTarget target,
        CancellationToken cancellationToken)
    {
        // The canary service task definition is not proof of the restored revision.
        // Traffic is on the stable target group, so only that service's task definition counts.
        var stableServiceName = GetParameter(spec.Parameters, "aws.ecs.stable_service");
        string? stableTaskDefinition = null;
        var identityAuthoritative = false;
        if (!string.IsNullOrWhiteSpace(stableServiceName))
        {
            var stable = await EcsClient.DescribeServiceAsync(
                    target.Cluster!,
                    stableServiceName,
                    target.Region,
                    cancellationToken)
                .ConfigureAwait(false);
            stableTaskDefinition = stable.TaskDefinitionArn;
            identityAuthoritative = !string.IsNullOrWhiteSpace(stableTaskDefinition);
        }

        var health = await AlbClient.DescribeTargetHealthAsync(
                target.StableTargetGroupArn!,
                target.Region,
                cancellationToken)
            .ConfigureAwait(false);
        var functionalQuery = await RollbackDataPlaneCompletion.ProbeFunctionalQueryAsync(
                DataPlaneProbe,
                spec.Parameters,
                cancellationToken)
            .ConfigureAwait(false);
        var identityProven = identityAuthoritative &&
            string.Equals(stableTaskDefinition, spec.CurrentRevision, StringComparison.Ordinal);
        var decision = RollbackDataPlaneCompletion.Evaluate(
            new RollbackDataPlaneEvidence
            {
                RoutingConverged = true,
                PriorRevisionIdentityProven = identityProven,
                ServingIdentityMismatched = identityAuthoritative && !identityProven,
                ServingRevision = stableTaskDefinition,
                HealthyEndpointCount = health.HealthyCount,
                RegisteredEndpointCount = health.RegisteredCount,
                FunctionalQuery = functionalQuery,
                RollbackStartedAt = RollbackDataPlaneCompletion.ReadObservationStartedAt(spec.Parameters),
                Window = RollbackDataPlaneCompletion.ReadObservationWindow(spec.Parameters)
            },
            DateTimeOffset.UtcNow);
        return RollbackDataPlaneCompletion.ToDeployObservation(decision, operation.ProviderOperationId);
    }

    private static bool IsAwsRuntimeException(Exception ex)
        => ex is AmazonServiceException or AmazonClientException or HttpRequestException;

    private static bool IsTransientAwsException(Exception ex)
    {
        if (ex is HttpRequestException)
        {
            return true;
        }

        if (ex is AmazonServiceException serviceException)
        {
            if (serviceException.StatusCode is HttpStatusCode.InternalServerError
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout
                or HttpStatusCode.TooManyRequests)
            {
                return true;
            }

            if (serviceException.ErrorCode is "Throttling" or "ThrottlingException" or "RequestLimitExceeded" or "TooManyRequestsException")
            {
                return true;
            }
        }

        return false;
    }

    private static DeployObservation ReplacingTargetsObservation(WorkflowOperationRecord operation, string? observedRevision)
        => new()
        {
            Status = WorkflowOperationStatus.Reconciling,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = observedRevision,
            Message = "ECS is replacing load balancer targets; waiting for the new targets' first health checks."
        };

    private static DeployObservation TransientRetryObservation(WorkflowOperationRecord operation, string message)
        => new()
        {
            Status = operation.Status,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = operation.ObservedState,
            Message = message
        };

    private static DeployObservation SanitizedFailure(WorkflowOperationRecord operation, Exception ex)
        => new()
        {
            Status = WorkflowOperationStatus.Failed,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = operation.ObservedState,
            // Provider error text can contain ARNs, request IDs, account hints, or other
            // internals. The raw error already went to the structured log; the operator
            // surface gets a stable, generic message that points at the log for diagnosis.
            Message = ResolveAwsFailureMessage(ex)
        };

    private static DeploySubmissionResult SanitizedSubmissionFailure(Exception ex)
        => new()
        {
            Status = WorkflowOperationStatus.Failed,
            // Mirror the ObserveAsync sanitization contract for the submission path.
            // The raw AWS error is already in the structured log; the durable operation
            // record gets a stable, generic message and operators consult logs for the
            // underlying provider detail.
            Message = ResolveAwsFailureMessage(ex)
        };

    private static string ResolveAwsFailureMessage(Exception ex)
        => ex switch
        {
            AmazonECSException => "ECS state lookup failed for this rollout. Check the deploy controller logs for the underlying AWS error.",
            AmazonElasticLoadBalancingV2Exception => "ALB state lookup failed for this rollout. Check the deploy controller logs for the underlying AWS error.",
            // AmazonClientException covers SDK-side failures that never reach AWS:
            // credential resolution, profile lookup, instance metadata errors,
            // network failures before request submission. AmazonServiceException
            // without an ECS/ALB subtype falls through to the same generic message.
            _ => "AWS state lookup failed for this rollout. Check the deploy controller logs for the underlying AWS error."
        };

    private static AwsAlbTargetGroupWeight[] BuildWeights(
        string canaryTargetGroupArn,
        int canaryWeight,
        string stableTargetGroupArn,
        int stableWeight)
        =>
        [
            new AwsAlbTargetGroupWeight { TargetGroupArn = canaryTargetGroupArn, Weight = canaryWeight },
            new AwsAlbTargetGroupWeight { TargetGroupArn = stableTargetGroupArn, Weight = stableWeight }
        ];

    private static AwsAlbWeightSummary SummarizeAlbWeights(
        AwsAlbListenerRuleState state,
        AwsEcsAlbDeployTarget target)
    {
        var canaryShare = 0;
        var stableShare = 0;
        var hasUnexpectedTargets = false;
        foreach (var entry in state.TargetGroupWeights)
        {
            if (string.Equals(entry.TargetGroupArn, target.CanaryTargetGroupArn, StringComparison.OrdinalIgnoreCase))
            {
                canaryShare = entry.Weight;
            }
            else if (string.Equals(entry.TargetGroupArn, target.StableTargetGroupArn, StringComparison.OrdinalIgnoreCase))
            {
                stableShare = entry.Weight;
            }
            else if (entry.Weight != 0)
            {
                // A third target group with non-zero weight breaks the canary/stable
                // contract because traffic could leak to a target the controller does
                // not own. Zero-weighted strays are tolerated; they receive nothing.
                hasUnexpectedTargets = true;
            }
        }

        return new AwsAlbWeightSummary
        {
            CanaryShare = canaryShare,
            StableShare = stableShare,
            Sum = canaryShare + stableShare,
            HasUnexpectedTargets = hasUnexpectedTargets
        };
    }

    private static AwsEcsDeploymentConvergence EvaluateDeploymentConvergence(
        AwsEcsServiceState state,
        string desiredTaskDefinitionArn)
    {
        // Some service shapes (CODE_DEPLOY, services without rolling-update history)
        // return no per-deployment entries. Fall back to the aggregate counts the
        // service exposes; the runbook documents this as best-effort because ECS is
        // not advertising deployment-level signal.
        if (state.Deployments.Count == 0)
        {
            var taskDefMatches = string.Equals(state.TaskDefinitionArn, desiredTaskDefinitionArn, StringComparison.Ordinal);
            if (!taskDefMatches)
            {
                return new AwsEcsDeploymentConvergence
                {
                    IsConverged = false,
                    Reason = $"service is reporting task definition '{state.TaskDefinitionArn ?? "<unknown>"}' instead of the desired '{desiredTaskDefinitionArn}'",
                    PrimaryTaskDefinitionArn = state.TaskDefinitionArn
                };
            }

            var aggregateConverged = state.RunningCount >= state.DesiredCount && state.PendingCount == 0;
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = aggregateConverged,
                Reason = aggregateConverged
                    ? "service is at steady state on the desired task definition"
                    : $"service is still rolling (running={state.RunningCount}, desired={state.DesiredCount}, pending={state.PendingCount})",
                PrimaryTaskDefinitionArn = state.TaskDefinitionArn
            };
        }

        var primary = state.Deployments.FirstOrDefault(
            deployment => string.Equals(deployment.Status, "PRIMARY", StringComparison.OrdinalIgnoreCase));

        if (primary == null)
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = "ECS did not return a PRIMARY deployment for this service",
                PrimaryTaskDefinitionArn = state.TaskDefinitionArn
            };
        }

        if (!string.Equals(primary.TaskDefinitionArn, desiredTaskDefinitionArn, StringComparison.Ordinal))
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"PRIMARY deployment is on task definition '{primary.TaskDefinitionArn ?? "<unknown>"}' instead of the desired '{desiredTaskDefinitionArn}'",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        // RolloutState is null for non-rolling-update deployment types and for
        // services behind a Classic Load Balancer; treat null as no signal and
        // rely on counts. IN_PROGRESS / FAILED are explicit reasons to keep
        // the operation in Reconciling.
        if (!string.IsNullOrEmpty(primary.RolloutState) &&
            !string.Equals(primary.RolloutState, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            var reasonSuffix = string.IsNullOrEmpty(primary.RolloutStateReason)
                ? string.Empty
                : $" ({primary.RolloutStateReason})";
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"PRIMARY deployment rollout state is '{primary.RolloutState}'{reasonSuffix}",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        if (primary.RunningCount < primary.DesiredCount || primary.PendingCount > 0)
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"PRIMARY deployment is still rolling (running={primary.RunningCount}, desired={primary.DesiredCount}, pending={primary.PendingCount})",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        // Old ACTIVE deployments still serving tasks mean traffic could land on a
        // previous task definition. The PRIMARY may be at steady state but the
        // rollout is not yet complete until those drain.
        var lingeringActive = state.Deployments.Count(deployment =>
            string.Equals(deployment.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase) &&
            deployment.RunningCount > 0);

        if (lingeringActive > 0)
        {
            return new AwsEcsDeploymentConvergence
            {
                IsConverged = false,
                Reason = $"{lingeringActive} ACTIVE deployment{(lingeringActive == 1 ? string.Empty : "s")} still serving tasks on a previous task definition",
                PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
            };
        }

        return new AwsEcsDeploymentConvergence
        {
            IsConverged = true,
            Reason = "PRIMARY deployment is at steady state",
            PrimaryTaskDefinitionArn = primary.TaskDefinitionArn
        };
    }

    private static bool IsCanaryDeploymentSettled(AwsEcsServiceState state)
    {
        // After the listener rule shifts to stable=100 the canary service is no longer
        // receiving traffic, so the rollback is effectively complete once ECS has
        // finished any in-flight rolling update. PendingCount == 0 means the service is
        // at steady state; running tasks may remain warm for the next rollout. An
        // INACTIVE service is a synthetic steady state too — there are no tasks to
        // settle.
        if (string.Equals(state.Status, "INACTIVE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return state.PendingCount == 0;
    }

    private static AwsEcsAlbDeployTarget ResolveTarget(DeployOperationSpec spec)
    {
        var parameters = spec.Parameters;
        return new AwsEcsAlbDeployTarget
        {
            Region = GetParameter(parameters, "aws.region"),
            Cluster = GetParameter(parameters, "aws.ecs.cluster"),
            CanaryService = GetParameter(parameters, "aws.ecs.canary_service")
                ?? GetParameter(parameters, "aws.ecs.service")
                ?? spec.TargetName,
            ListenerRuleArn = GetParameter(parameters, "aws.alb.listener_rule_arn"),
            CanaryTargetGroupArn = GetParameter(parameters, "aws.alb.canary_target_group_arn"),
            StableTargetGroupArn = GetParameter(parameters, "aws.alb.stable_target_group_arn")
        };
    }

    private static void EnsureValidTarget(AwsEcsAlbDeployTarget target, bool requireAlbRouting = true)
    {
        if (string.IsNullOrWhiteSpace(target.Cluster) ||
            string.IsNullOrWhiteSpace(target.CanaryService) ||
            (requireAlbRouting &&
             (string.IsNullOrWhiteSpace(target.ListenerRuleArn) ||
              string.IsNullOrWhiteSpace(target.CanaryTargetGroupArn) ||
              string.IsNullOrWhiteSpace(target.StableTargetGroupArn))))
        {
            throw new InvalidOperationException("AWS ECS/ALB deploy target is missing cluster, canary service, listener rule, or target group metadata.");
        }
    }

    private static string? GetParameter(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static bool TryResolveCanaryWeightPercentage(
        IReadOnlyDictionary<string, string> parameters,
        out int? weight,
        out string? error)
    {
        var rawValue = GetParameter(parameters, "aws.ecs.canary_weight_percentage")
            ?? GetParameter(parameters, "deployment.canary_weight_percentage");
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            weight = null;
            error = null;
            return true;
        }

        if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPercentage))
        {
            weight = null;
            error = "AWS ECS/ALB canary weight must be an integer percentage between 1 and 99.";
            return false;
        }

        if (parsedPercentage <= 0 || parsedPercentage >= 100)
        {
            weight = null;
            error = "AWS ECS/ALB canary weight must be greater than 0 and less than 100 percent.";
            return false;
        }

        weight = parsedPercentage;
        error = null;
        return true;
    }

    private static Activity? StartActivity(string activityName, WorkflowOperationRecord operation, AwsEcsAlbDeployTarget target)
    {
        var activity = HonuaTelemetry.ActivitySource.StartActivity(activityName, ActivityKind.Internal);
        if (activity == null)
        {
            return null;
        }

        activity.SetTag(HonuaTelemetry.Tags.Operation, AdapterBackendName);
        activity.SetTag(ControlPlaneTelemetry.Tags.Backend, AdapterBackendName);
        activity.SetTag(ControlPlaneTelemetry.Tags.TargetKind, DeployTargetKind.AwsEcs.ToString());
        activity.SetTag("honua.controlplane.operation_id", operation.OperationId);
        if (operation.Deploy is { } deploy)
        {
            activity.SetTag("honua.controlplane.target_id", deploy.TargetId);
        }

        if (!string.IsNullOrWhiteSpace(target.Cluster))
        {
            activity.SetTag("honua.controlplane.aws.ecs.cluster", target.Cluster);
        }

        if (!string.IsNullOrWhiteSpace(target.CanaryService))
        {
            activity.SetTag("honua.controlplane.aws.ecs.canary_service", target.CanaryService);
        }

        return activity;
    }

    private sealed record AwsEcsAlbDeployTarget
    {
        public string? Region { get; init; }

        public string? Cluster { get; init; }

        public string? CanaryService { get; init; }

        public string? ListenerRuleArn { get; init; }

        public string? CanaryTargetGroupArn { get; init; }

        public string? StableTargetGroupArn { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(9089, LogLevel.Information, "Submitted ECS/ALB deploy workflow operation {OperationId} for target {TargetId} ({Cluster}:{CanaryService}) to task definition {DesiredRevision}")]
        public static partial void OperationSubmitted(ILogger logger, string operationId, string targetId, string cluster, string canaryService, string desiredRevision);

        [LoggerMessage(9090, LogLevel.Warning, "Rollback requested for ECS/ALB workflow operation {OperationId} targeting {TargetId} ({Cluster}:{CanaryService})")]
        public static partial void RollbackRequested(ILogger logger, string operationId, string targetId, string cluster, string canaryService);

        [LoggerMessage(9091, LogLevel.Information, "Promotion completed for ECS/ALB workflow operation {OperationId} targeting {TargetId} ({Cluster}:{CanaryService}) to task definition {DesiredRevision}")]
        public static partial void PromotionCompleted(ILogger logger, string operationId, string targetId, string cluster, string canaryService, string desiredRevision);

        [LoggerMessage(9092, LogLevel.Warning, "ECS/ALB state lookup failed for workflow operation {OperationId} targeting {TargetId}: {ErrorMessage}")]
        public static partial void StateLookupFailed(ILogger logger, string operationId, string targetId, string errorMessage);

        [LoggerMessage(9093, LogLevel.Debug, "Observed ECS/ALB canary service {CanaryService}: running={RunningCount} desired={DesiredCount} canaryWeight={CanaryWeight}")]
        public static partial void StateObserved(ILogger logger, string canaryService, int runningCount, int desiredCount, int canaryWeight);

        [LoggerMessage(9094, LogLevel.Warning, "ECS/ALB submission failed for workflow operation {OperationId} targeting {TargetId}: {ErrorMessage}")]
        public static partial void SubmissionFailed(ILogger logger, string operationId, string targetId, string errorMessage);

        [LoggerMessage(9095, LogLevel.Information, "Restored ALB listener-rule weights after a failed ECS/ALB submission for workflow operation {OperationId} targeting {TargetId} (rule {ListenerRuleArn})")]
        public static partial void AlbWeightsRestored(ILogger logger, string operationId, string targetId, string listenerRuleArn);

        [LoggerMessage(9096, LogLevel.Error, "Failed to restore ALB listener-rule weights after a failed ECS/ALB submission for workflow operation {OperationId} targeting {TargetId}: {ErrorMessage}")]
        public static partial void AlbWeightRestoreFailed(ILogger logger, string operationId, string targetId, string errorMessage);

        [LoggerMessage(9099, LogLevel.Warning, "Refused ECS/ALB workflow operation {OperationId} targeting {TargetId}: the task definition is not a revision of the service's own family")]
        public static partial void RevisionOutsideServiceFamily(ILogger logger, string operationId, string targetId);
    }
}
