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
        AppendStableServicePlan(spec, warnings);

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
        if (spec is { CanaryRamp: { IsValid: true, CurrentStepIndex: > 0 }, TrafficExposedAt: not null } &&
            ReleaseImageDigest.IsEcsTaskDefinitionArn(CandidateTaskDefinition(operation)))
        {
            return await AdvanceExposedCanaryAsync(operation, target, cancellationToken).ConfigureAwait(false);
        }

        if (RequiresCheckpoint(operation))
        {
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
            var holdsTrafficOnStable = IsStartingWithoutServingTasks(spec, canaryServiceState);
            var canaryShare = holdsTrafficOnStable ? 0 : (canaryWeight ?? 100);
            if (!holdsTrafficOnStable || HasNonZeroCanaryWeight(originalRuleState, target))
            {
                await SetCanaryShareAsync(target, canaryShare, cancellationToken).ConfigureAwait(false);
                albWeightsShifted = true;
            }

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
                Message = holdsTrafficOnStable
                    ? FormatHeldSubmissionMessage(target, spec)
                    : FormatRoutedSubmissionMessage(target, spec, canaryWeight)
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

            if (EcsTaskDefinitionRevision.IsRevisionArn(spec.DesiredRevision) && IsTransientAwsException(ex))
            {
                throw new DeployProviderTransientException("ECS/ALB submission hit a transient AWS error.", ex);
            }

            return SanitizedSubmissionFailure(ex);
        }
    }
}
