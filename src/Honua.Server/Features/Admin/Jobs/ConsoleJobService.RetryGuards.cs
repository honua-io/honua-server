// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.Admin.Jobs;

internal sealed partial class ConsoleJobService
{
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

    private ConsoleJobActionDescriptor BuildRetryActionDescriptor(
        ExecutionJobRecord job,
        RetryDispatch retryDispatch,
        RetryActionContext actionContext)
    {
        var retryGuard = retryDispatch.IsAllowed
            ? EvaluateRetryGuards(job)
            : RetryGuardEvaluation.Allow(Array.Empty<string>());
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
