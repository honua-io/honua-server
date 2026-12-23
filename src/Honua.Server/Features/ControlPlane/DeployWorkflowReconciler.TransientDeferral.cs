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
    private const string TransientRetryMessagePrefix = "Retrying after a transient provider error";

    internal TimeSpan TransientFailureLimit { get; init; } = TimeSpan.FromMinutes(30);

    private async Task RecordTransientDeferralAsync(
        WorkflowOperationRecord? operation,
        DeployProviderTransientException failure,
        CancellationTokenSource reconciliationCancellation)
    {
        if (reconciliationCancellation.IsCancellationRequested ||
            operation is not { Kind: WorkflowOperationKind.Deploy, Deploy: not null } ||
            IsTerminal(operation.Status))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var failingSince = ReadTransientFailureSince(operation.Deploy) ?? now;
        if (now - failingSince >= TransientFailureLimit)
        {
            Log.TransientProviderErrorEscalated(logger, operation.OperationId, failure.Message);
            await SaveUnlessCancelledAsync(
                    RequiringManualIntervention(
                        operation,
                        "Provider calls kept failing transiently past the retry limit; verify provider state before retrying.",
                        failure.Message),
                    reconciliationCancellation)
                .ConfigureAwait(false);
            return;
        }

        Log.TransientProviderErrorDeferred(logger, operation.OperationId, failure.Message);
        var deferred = WithTransientDeferral(operation, failingSince, failure.Message) with { UpdatedAt = now };
        await SaveUnlessCancelledAsync(deferred, reconciliationCancellation).ConfigureAwait(false);
    }

    internal static WorkflowOperationRecord WithTransientDeferral(
        WorkflowOperationRecord operation,
        DateTimeOffset failingSince,
        string failureMessage)
    {
        var since = failingSince.ToString("O", CultureInfo.InvariantCulture);
        return operation with
        {
            ErrorMessage = $"{TransientRetryMessagePrefix} since {since}: {failureMessage}",
            Deploy = operation.Deploy! with
            {
                Parameters = new Dictionary<string, string>(operation.Deploy.Parameters, StringComparer.Ordinal)
                {
                    [TransientFailureSinceParameterKey] = since
                }
            }
        };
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
        => deploy.Parameters.TryGetValue(TransientFailureSinceParameterKey, out var raw) &&
           DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since)
            ? since
            : null;
}
