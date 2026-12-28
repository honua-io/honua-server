// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class DeployWorkflowReconciler
{
    // The rollback-failure count is carried in the deploy parameters so the attempt budget survives without a separate store.
    internal const string RollbackTransientAttemptsParameterKey = "deployment.rollback.transient_attempts";

    internal const string RollbackObservationStartedAtParameterKey = "deployment.rollback.observation_started_at";

    // The rollback-settling duration is clamped so provider polling cannot become unbounded.
    internal const string RollbackObservationTimeoutSecondsParameterKey = "deployment.rollback.observation_timeout_seconds";

    internal const string RollbackRetryBudgetParameterKey = "deployment.rollback.retry_budget";

    private const int DefaultRollbackRetryBudget = 3;
    private const int MaximumRollbackRetryBudget = 10;
    private static readonly TimeSpan DefaultRollbackObservationTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumRollbackObservationTimeout = TimeSpan.FromMinutes(30);

    private static WorkflowOperationRecord ApplyRollbackObservationTimeout(
        WorkflowOperationRecord previous,
        WorkflowOperationRecord current,
        DeployObservation observation)
    {
        if (previous.Status != WorkflowOperationStatus.RollbackRequested || current.Deploy == null)
        {
            return current;
        }

        if (observation.Status == WorkflowOperationStatus.RolledBack)
        {
            // The rollback requested on an earlier cycle (by the reconciler or out of band) has settled:
            // the previous revision is fully recovered, so the protection window closes here too,
            // not only when RollbackAsync itself reports RolledBack.
            return current with { Deploy = WithoutProtection(WithoutRollbackAttempts(current.Deploy)) };
        }

        // The bound follows the preserved rollback intent, so a backend that keeps reporting a forward
        // status cannot hold the operation open indefinitely.
        if (current.Status != WorkflowOperationStatus.RollbackRequested)
        {
            return current;
        }

        var now = DateTimeOffset.UtcNow;
        var startedAt = ReadRollbackObservationStartedAt(current.Deploy) ?? now;
        var deploy = WithRollbackObservationStartedAt(current.Deploy, startedAt);
        var detail = observation.Message ?? "Provider evidence remains incomplete.";
        var timeout = ResolveRollbackObservationTimeout(current.Deploy);
        if (now - startedAt < timeout)
        {
            var isRetryable = string.Equals(
                current.CurrentPhase,
                DeployWorkflowService.RollbackSubmissionRetryablePhase,
                StringComparison.Ordinal);
            return current with
            {
                Deploy = deploy,
                CurrentPhase = isRetryable
                    ? current.CurrentPhase
                    : $"Rollback evidence remains incomplete and will be retried until the {timeout.TotalSeconds:0}-second observation timeout. {detail}",
                ErrorMessage = isRetryable ? current.ErrorMessage : null
            };
        }

        return current with
        {
            Status = WorkflowOperationStatus.ManualInterventionRequired,
            UpdatedAt = now,
            CompletedAt = now,
            Deploy = WithProtectionPhase(deploy, DeployProtectionPhase.Unavailable, "rollback-observation-timeout"),
            CurrentPhase = $"Automatic rollback could not prove the requested prior revision within the {timeout.TotalSeconds:0}-second observation timeout and requires manual intervention. {detail}",
            ErrorMessage = $"Automatic rollback evidence remained incomplete after the {timeout.TotalSeconds:0}-second observation timeout: {detail}"
        };
    }

    private const string PendingRollbackRetryReason = "Retrying the automatic rollback that a transient provider error interrupted.";

    private static bool HasPendingRollbackRetry(WorkflowOperationRecord operation)
        => operation.Deploy is { } spec && ReadRollbackAttempts(spec) > 0;

    private static int ReadRollbackAttempts(DeployOperationSpec spec)
        => spec.Parameters.TryGetValue(RollbackTransientAttemptsParameterKey, out var raw) &&
           int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var attempts) &&
           attempts > 0
            ? attempts
            : 0;

    private static DateTimeOffset? ReadRollbackObservationStartedAt(DeployOperationSpec spec)
        => ReadTimestamp(spec, RollbackObservationStartedAtParameterKey);

    private static DateTimeOffset? ReadTimestamp(DeployOperationSpec spec, string parameterKey)
        => spec.Parameters.TryGetValue(parameterKey, out var raw) &&
           DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp)
            ? timestamp
            : null;

    private static int ResolveRollbackRetryBudget(DeployOperationSpec spec)
    {
        if (spec.Parameters.TryGetValue(RollbackRetryBudgetParameterKey, out var raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var budget) &&
            budget > 0)
        {
            // Clamp so a misconfiguration can never create an unbounded retry loop — a
            // persistently-failing rollback always escalates eventually.
            return Math.Min(budget, MaximumRollbackRetryBudget);
        }

        return DefaultRollbackRetryBudget;
    }

    internal static DeployOperationSpec WithRollbackAttempts(DeployOperationSpec spec, int attempts)
        => spec with
        {
            Parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal)
            {
                [RollbackTransientAttemptsParameterKey] = attempts.ToString(CultureInfo.InvariantCulture)
            }
        };

    private static TimeSpan ResolveRollbackObservationTimeout(DeployOperationSpec spec)
    {
        if (spec.Parameters.TryGetValue(RollbackObservationTimeoutSecondsParameterKey, out var raw) &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0)
        {
            return TimeSpan.FromSeconds(Math.Min(seconds, MaximumRollbackObservationTimeout.TotalSeconds));
        }

        return DefaultRollbackObservationTimeout;
    }

    private static DeployOperationSpec WithRollbackObservationStartedAt(DeployOperationSpec spec, DateTimeOffset startedAt)
        => WithTimestamp(spec, RollbackObservationStartedAtParameterKey, startedAt);

    private static DeployOperationSpec WithTimestamp(DeployOperationSpec spec, string parameterKey, DateTimeOffset timestamp)
        => spec with
        {
            Parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal)
            {
                [parameterKey] = timestamp.ToString("O", CultureInfo.InvariantCulture)
            }
        };

    internal static DeployOperationSpec WithoutRollbackAttempts(DeployOperationSpec spec)
    {
        if (!spec.Parameters.ContainsKey(RollbackTransientAttemptsParameterKey) &&
            !spec.Parameters.ContainsKey(RollbackObservationStartedAtParameterKey))
        {
            return spec;
        }

        var parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal);
        parameters.Remove(RollbackTransientAttemptsParameterKey);
        parameters.Remove(RollbackObservationStartedAtParameterKey);
        return spec with { Parameters = parameters };
    }
}
