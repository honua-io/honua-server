// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class AwsEcsAlbDeployBackend : IResumableDeployBackend
{
    public bool CanResumeSubmission(WorkflowOperationRecord operation)
        => operation.Deploy is { } spec && EcsTaskDefinitionRevision.IsRevisionArn(spec.DesiredRevision);

    public Task<DeploySubmissionResult> PrepareSubmissionAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken)
        => DeferOnTransientAwsErrorAsync(() => PrepareSubmissionCoreAsync(operation, cancellationToken), "ECS deploy preparation");

    public Task<DeploySubmissionResult> ResumeSubmissionAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken)
        => DeferOnTransientAwsErrorAsync(() => ResumeSubmissionCoreAsync(operation, cancellationToken), "ECS deploy submission");

    private async Task<DeploySubmissionResult> PrepareSubmissionCoreAsync(
        WorkflowOperationRecord operation, CancellationToken cancellationToken)
    {
        var spec = operation.Deploy!;
        var target = ResolveTarget(spec);
        EnsureValidTarget(target, requireAlbRouting: true);
        var canary = await EcsClient.DescribeServiceAsync(target.Cluster!, target.CanaryService!, target.Region, cancellationToken)
            .ConfigureAwait(false);
        var serving = canary.TaskDefinitionArn;
        if (DistinctStableService(spec) is { } stableName)
        {
            var stable = await EcsClient.DescribeServiceAsync(target.Cluster!, stableName, target.Region, cancellationToken).ConfigureAwait(false);
            var rule = await AlbClient.GetListenerRuleWeightsAsync(target.ListenerRuleArn!, target.Region, cancellationToken).ConfigureAwait(false);
            serving = stable.TaskDefinitionArn;

            // The deploy sends the remaining share, and any rollback, to the stable service.
            if (SummarizeAlbWeights(rule, target).StableShare == 0 &&
                (!string.Equals(canary.TaskDefinitionArn, serving, StringComparison.Ordinal) || IsStillRollingTo(stable, serving)))
            {
                return RefusedSubmission(StableServiceBehindMessage);
            }
        }

        return IsAllowedServiceRevision(spec.DesiredRevision, canary.TaskDefinitionArn) && IsAllowedServiceRevision(spec.DesiredRevision, serving)
            ? new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted, ObservedRevision = serving }
            : RefusedSubmission(RevisionOutsideServiceFamilyMessage);
    }

    private async Task<DeploySubmissionResult> ResumeSubmissionCoreAsync(
        WorkflowOperationRecord operation, CancellationToken cancellationToken)
    {
        var spec = operation.Deploy!;
        var target = ResolveTarget(spec);
        _ = TryResolveCanaryWeightPercentage(spec.Parameters, out var configuredWeight, out _);
        var canary = await EcsClient.DescribeServiceAsync(target.Cluster!, target.CanaryService!, target.Region, cancellationToken)
            .ConfigureAwait(false);
        if (HasFailedRollout(canary, spec.DesiredRevision))
        {
            return ResumedSubmission(operation, "The interrupted ECS rollout failed; the next observation decides on the rollback.");
        }

        var rule = await AlbClient.GetListenerRuleWeightsAsync(target.ListenerRuleArn!, target.Region, cancellationToken).ConfigureAwait(false);
        var weights = SummarizeAlbWeights(rule, target);
        // Observation makes the first shift, once the candidate has healthy targets.
        var holdsTrafficOnStable = IsStartingWithoutServingTasks(spec, canary) ||
            (CanStartWithTrafficOnStable(spec) && weights.MatchesExpectedShare(0));
        var share = holdsTrafficOnStable ? 0 : configuredWeight ?? 100;
        var progress = new SubmissionProgress
        {
            CandidateRevision = spec.DesiredRevision,
            RunningRevision = canary.TaskDefinitionArn,
            TargetShare = share,
            Weights = weights
        };
        if (!progress.IsComplete)
        {
            await EnsureResumedChangeAdmittedAsync(operation, cancellationToken).ConfigureAwait(false);
            await MakeMissingChangesAsync(target, progress, cancellationToken).ConfigureAwait(false);
        }

        Log.OperationSubmitted(logger, operation.OperationId, spec.TargetId, target.Cluster!, target.CanaryService!, spec.DesiredRevision);
        return ResumedSubmission(operation, holdsTrafficOnStable
            ? FormatHeldSubmissionMessage(target, spec)
            : FormatRoutedSubmissionMessage(target, spec, share));
    }

    private sealed record SubmissionProgress
    {
        public required string CandidateRevision { get; init; }

        public required string? RunningRevision { get; init; }

        public required int TargetShare { get; init; }

        public required AwsAlbWeightSummary Weights { get; init; }

        public bool RunsCandidate => string.Equals(RunningRevision, CandidateRevision, StringComparison.Ordinal);

        public bool IsRouted => Weights.MatchesExpectedShare(TargetShare);

        public bool ExceedsTargetShare => Weights.CanaryShare > TargetShare;

        public bool IsComplete => RunsCandidate && IsRouted;
    }

    // Until the service runs the candidate, the canary carries no more than the smaller of the current and the target share.
    private async Task MakeMissingChangesAsync(AwsEcsAlbDeployTarget target, SubmissionProgress progress, CancellationToken cancellationToken)
    {
        if (progress.ExceedsTargetShare)
        {
            await SetCanaryShareAsync(target, progress.TargetShare, cancellationToken).ConfigureAwait(false);
        }

        if (!progress.RunsCandidate)
        {
            await EcsClient.UpdateServiceTaskDefinitionAsync(target.Cluster!, target.CanaryService!,
                progress.CandidateRevision, target.Region, cancellationToken).ConfigureAwait(false);
        }

        if (!progress.IsRouted && !progress.ExceedsTargetShare)
        {
            await SetCanaryShareAsync(target, progress.TargetShare, cancellationToken).ConfigureAwait(false);
        }
    }

    private static DeploySubmissionResult ResumedSubmission(WorkflowOperationRecord operation, string message)
    {
        var target = ResolveTarget(operation.Deploy!);
        return new DeploySubmissionResult
        {
            Status = WorkflowOperationStatus.Submitted,
            ProviderOperationId = $"{target.Cluster}:{target.CanaryService}",
            ObservedRevision = operation.Deploy!.CurrentRevision,
            Message = message
        };
    }

    private Task<AwsAlbListenerRuleState> SetCanaryShareAsync(AwsEcsAlbDeployTarget target, int share, CancellationToken cancellationToken)
        => AlbClient.UpdateListenerRuleWeightsAsync(target.ListenerRuleArn!,
            BuildWeights(target.CanaryTargetGroupArn!, share, target.StableTargetGroupArn!, 100 - share),
            target.Region, cancellationToken);

    // The interrupted call may have shifted traffic to a canary service that does not run the candidate yet.
    // While an alarm holds the rest of the submission, that share belongs on the stable service.
    private async Task EnsureResumedChangeAdmittedAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureAlarmAdmissionAsync(operation.Deploy!, cancellationToken).ConfigureAwait(false);
        }
        catch (DeployAdmissionBlockedException) when (DistinctStableService(operation.Deploy!) is not null)
        {
            await ReturnTrafficToStableAsync(operation, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static DeploySubmissionResult RefusedSubmission(string reason)
        => new() { Status = WorkflowOperationStatus.Failed, Message = reason };
}
