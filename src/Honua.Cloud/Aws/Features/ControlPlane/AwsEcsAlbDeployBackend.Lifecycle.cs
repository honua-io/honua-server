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

internal sealed partial class AwsEcsAlbDeployBackend
{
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

        using var activity = StartActivity(ControlPlaneTelemetry.Activities.BackendPromote, operation, target);

        if (RequiresCheckpoint(operation) && spec.TrafficExposedAt is null)
        {
            return await DeferOnTransientAwsErrorAsync(
                    () => ExposeCheckpointedCandidateAsync(operation, spec, target, cancellationToken), "ECS traffic exposure")
                .ConfigureAwait(false);
        }

        await EnsureAlarmAdmissionAsync(spec, cancellationToken).ConfigureAwait(false);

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

            if (!singleServiceImageRollout)
            {
                await EnsureCandidateReadyForAllTrafficAsync(operation, target, cancellationToken).ConfigureAwait(false);
            }

            await EcsClient.UpdateServiceTaskDefinitionAsync(target.Cluster!, target.CanaryService!,
                CandidateTaskDefinition(operation)!, target.Region, cancellationToken).ConfigureAwait(false);

            if (!singleServiceImageRollout || HasDualTargetGroupRouting(target))
            {
                await SetCanaryShareAsync(target, 100, cancellationToken).ConfigureAwait(false);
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
            if (IsTransientAwsException(ex))
            {
                throw new DeployProviderTransientException("ECS/ALB promotion hit a transient AWS error.", ex);
            }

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
            await ReturnTrafficToStableAsync(operation, cancellationToken).ConfigureAwait(false);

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
            if (IsReplacingTasksWithThePriorRevision(operation, stable))
            {
                return StableRollbackInProgress(operation, stable);
            }

            identityAuthoritative = !string.IsNullOrWhiteSpace(stableTaskDefinition);
        }

        var health = await AlbClient.DescribeTargetHealthAsync(
                target.StableTargetGroupArn!,
                target.Region,
                cancellationToken)
            .ConfigureAwait(false);
        var functionalQuery = await RollbackDataPlaneCompletion.ProbeFunctionalQueryDetailAsync(
                new RollbackProbeContext(DataPlaneProbe, spec.Parameters, logger),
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
                FunctionalQuery = functionalQuery.Verdict,
                FunctionalQueryDetail = functionalQuery.Detail,
                RollbackStartedAt = RollbackDataPlaneCompletion.ReadObservationStartedAt(spec.Parameters),
                Window = RollbackDataPlaneCompletion.ReadObservationWindow(spec.Parameters)
            },
            DateTimeOffset.UtcNow);
        return RollbackDataPlaneCompletion.ToDeployObservation(decision, operation.ProviderOperationId);
    }

    private static bool IsAwsRuntimeException(Exception ex)
        => ex is AmazonServiceException or AmazonClientException || AwsTransientErrors.IsConnectionFailure(ex);

    private static bool IsTransientAwsException(Exception ex) => AwsTransientErrors.IsTransient(ex);

    private static DeployObservation TransientRetryObservation(WorkflowOperationRecord operation, string message)
        => new()
        {
            Status = operation.Status,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = operation.ObservedState,
            Message = message,
            IsTransientFailure = true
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
}
