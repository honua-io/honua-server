// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Admin.Exports;

namespace Honua.Server.Features.Admin.Jobs;

internal sealed partial class ConsoleJobService
{
    private static IReadOnlyList<string> MergeRetainedArtifacts(
        IReadOnlyList<string> retainedArtifacts,
        IReadOnlyList<string> committedEffects)
        => committedEffects.Count == 0
            ? retainedArtifacts
            : retainedArtifacts.Concat(committedEffects).Distinct(StringComparer.Ordinal).ToArray();

    private async Task<RetryGuardEvaluation> EvaluateRetryEligibilityAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        var exportBlocked = await ExportUnpublishGuard
            .TryGetRetryBlockedMessageAsync(serviceProvider, job, cancellationToken)
            .ConfigureAwait(false);
        return exportBlocked is not null
            ? RetryGuardEvaluation.Deny(exportBlocked)
            : EvaluateRetryGuards(job);
    }

    private async Task<(bool Allowed, string? DisabledReason)> ResolveDiagnosticRetryOutcomeAsync(
        ExecutionJobRecord job,
        RetryDispatch dispatch,
        bool canExecute,
        CancellationToken cancellationToken)
    {
        if (!canExecute)
        {
            return (false, "execute permission required");
        }

        if (!dispatch.IsAllowed)
        {
            return (false, ResolveRetryDisabledReason(canExecute, dispatch.DisabledReason));
        }

        var eligibility = await EvaluateRetryEligibilityAsync(job, cancellationToken).ConfigureAwait(false);
        return eligibility.IsAllowed
            ? (true, null)
            : (false, eligibility.RefusalReason ?? "not retryable");
    }

    private RetryGuardEvaluation EvaluateRetryGuards(ExecutionJobRecord job)
    {
        IReadOnlyList<string> retainedArtifacts = Array.Empty<string>();
        foreach (var guard in serviceProvider.GetServices<IExecutionJobRetryGuard>())
        {
            var decision = guard.EvaluateRetry(job);
            if (decision is null)
            {
                continue;
            }

            if (!decision.Allowed)
            {
                return RetryGuardEvaluation.Deny(
                    decision.RefusalReason ?? "The durable resource budget does not permit another attempt.");
            }

            if (decision.ArtifactReferences.Count > 0)
            {
                retainedArtifacts = retainedArtifacts
                    .Concat(decision.ArtifactReferences)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
        }

        return RetryGuardEvaluation.Allow(retainedArtifacts);
    }

    private static ConsoleJobActionDescriptor BuildRetryActionDescriptor(
        RetryDispatch retryDispatch,
        RetryActionContext actionContext)
    {
        var retryGuard = actionContext.Eligibility;
        var allowed = actionContext.CanExecute && retryDispatch.IsAllowed && retryGuard.IsAllowed;
        return new ConsoleJobActionDescriptor
        {
            Name = "retry",
            Method = "POST",
            Href = actionContext.RetryHref,
            Allowed = allowed,
            DisabledReason = allowed
                ? null
                : !actionContext.CanExecute
                    ? "execute permission required"
                    : !retryDispatch.IsAllowed
                        ? ResolveRetryDisabledReason(actionContext.CanExecute, retryDispatch.DisabledReason)
                        : retryGuard.RefusalReason ?? "not retryable",
            RequiresApproval = actionContext.RequiresApproval
        };
    }

    private readonly record struct RetryActionContext
    {
        public required bool CanExecute { get; init; }

        public required string RetryHref { get; init; }

        public required bool RequiresApproval { get; init; }

        public required RetryGuardEvaluation Eligibility { get; init; }
    }

    private readonly record struct RetryGuardEvaluation
    {
        private RetryGuardEvaluation(string? refusalReason, IReadOnlyList<string> retainedArtifacts)
        {
            RefusalReason = refusalReason;
            RetainedArtifacts = retainedArtifacts;
        }

        public bool IsAllowed => RefusalReason is null;

        public string? RefusalReason { get; }

        public IReadOnlyList<string> RetainedArtifacts { get; }

        public static RetryGuardEvaluation Allow(IReadOnlyList<string> retainedArtifacts)
            => new(null, retainedArtifacts);

        public static RetryGuardEvaluation Deny(string refusalReason)
            => new(refusalReason, Array.Empty<string>());
    }
}
