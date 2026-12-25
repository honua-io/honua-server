// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    // The first transient failure of the current streak is carried in the deploy parameters, like the
    // telemetry breach streak, so the retry bound survives restarts without a separate store.
    internal const string TransientFailureSinceParameterKey = "reconcile.transient_failure_since";
    private const string TransientRetryMessagePrefix = "Retrying after a transient";

    private const int StepOutcomeSaveAttempts = 4;

    internal TimeSpan StepOutcomeSaveRetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    internal TimeSpan TransientFailureLimit { get; init; } = TimeSpan.FromMinutes(30);

    private async Task RecordTransientDeferralAsync(
        WorkflowOperationRecord? operation,
        Exception failure,
        CancellationTokenSource reconciliationCancellation)
    {
        if (reconciliationCancellation.IsCancellationRequested ||
            operation is not { Kind: WorkflowOperationKind.Deploy, Deploy: not null } ||
            IsTerminal(operation.Status))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var reason = DescribeTransientFailure(failure);
        var failingSince = ReadTransientFailureSince(operation.Deploy) ?? now;
        if (now - failingSince >= TransientFailureLimit)
        {
            Log.TransientErrorEscalated(logger, operation.OperationId, reason);
            await SaveUnlessCancelledAsync(
                    RequiringManualIntervention(
                        operation,
                        "Deploy steps kept failing transiently past the retry limit; verify provider state before retrying.",
                        reason),
                    reconciliationCancellation)
                .ConfigureAwait(false);
            return;
        }

        var deferred = WithTransientDeferral(operation, failingSince, failure) with { UpdatedAt = now };
        await SaveUnlessCancelledAsync(deferred, reconciliationCancellation).ConfigureAwait(false);
    }

    internal static WorkflowOperationRecord WithTransientDeferral(
        WorkflowOperationRecord operation,
        DateTimeOffset failingSince,
        Exception failure)
    {
        var since = failingSince.ToString("O", CultureInfo.InvariantCulture);
        var source = failure is DeployProviderTransientException ? "provider error" : "error";
        return operation with
        {
            ErrorMessage = $"{TransientRetryMessagePrefix} {source} since {since}: {DescribeTransientFailure(failure)}",
            Deploy = operation.Deploy! with
            {
                Parameters = new Dictionary<string, string>(operation.Deploy.Parameters, StringComparer.Ordinal)
                {
                    [TransientFailureSinceParameterKey] = since
                }
            }
        };
    }

    // Only a provider's own transient message is written for operators; other exception text can name hosts.
    private static string DescribeTransientFailure(Exception failure)
        => failure is DeployProviderTransientException
            ? failure.Message
            : $"The deploy pass failed due to {failure.GetType().Name}.";

    // A step that already ran is recorded again after a short store outage, so the next pass does not have to repeat it.
    private async Task<bool> SaveStepOutcomeAsync(WorkflowOperationRecord outcome, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await workflowStore.TrySetAsync(outcome, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < StepOutcomeSaveAttempts &&
                !cancellationToken.IsCancellationRequested &&
                ReleaseReconciliationTransientErrors.IsTransient(ex))
            {
                Log.WorkflowOperationReconcileFailed(logger, outcome.OperationId, ex);
                await Task.Delay(StepOutcomeSaveRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static WorkflowOperationRecord WithoutTransientDeferral(WorkflowOperationRecord operation)
    {
        if (operation.Deploy is not { } deploy || !deploy.Parameters.ContainsKey(TransientFailureSinceParameterKey))
        {
            return operation;
        }

        return operation with
        {
            ErrorMessage = operation.ErrorMessage?.StartsWith(TransientRetryMessagePrefix, StringComparison.Ordinal) == true
                ? null
                : operation.ErrorMessage,
            Deploy = deploy with
            {
                Parameters = WithoutOutageInRollbackObservation(deploy).Parameters
                    .Where(entry => entry.Key != TransientFailureSinceParameterKey)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
            }
        };
    }

    private static DateTimeOffset? ReadTransientFailureSince(DeployOperationSpec deploy)
        => ReadTimestamp(deploy, TransientFailureSinceParameterKey);
}
