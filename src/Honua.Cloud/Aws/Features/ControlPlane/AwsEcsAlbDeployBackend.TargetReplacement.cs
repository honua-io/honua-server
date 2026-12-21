// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class AwsEcsAlbDeployBackend
{
    internal const string TargetReplacementStartedAtParameterKey = "aws.ecs.target_replacement.started_at";

    // ECS replaces a task whose target failed its checks, and that target is deregistered (draining) before most
    // polls can see it unhealthy. A failing candidate can therefore look like a routine replacement for ever, so the
    // wait covers one health-check cycle plus task start-up and no more.
    internal static readonly TimeSpan TargetReplacementGracePeriod = TimeSpan.FromMinutes(3);

    private static DeployObservation ObserveTargetReplacement(
        WorkflowOperationRecord operation,
        string? observedRevision,
        DeployObservation rollback)
    {
        var parameters = operation.Deploy!.Parameters;
        var now = DateTimeOffset.UtcNow;
        if (ReadTargetReplacementStartedAt(parameters) is not { } startedAt)
        {
            return WaitingForTargetReplacement(operation, observedRevision,
                new Dictionary<string, string>(parameters, StringComparer.Ordinal)
                {
                    [TargetReplacementStartedAtParameterKey] = now.ToString("O", CultureInfo.InvariantCulture)
                });
        }

        return now - startedAt > TargetReplacementGracePeriod
            ? rollback with
            {
                ObservedRevision = observedRevision,
                Message = "ECS load balancer targets stayed short of the desired count after the replacement grace period; rollback is required."
            }
            : WaitingForTargetReplacement(operation, observedRevision, parameters);
    }

    private static DeployObservation ForgetTargetReplacementUnlessWaiting(DeployOperationSpec spec, DeployObservation observation)
    {
        if (observation.UpdatedDeployParameters is not null ||
            !spec.Parameters.ContainsKey(TargetReplacementStartedAtParameterKey))
        {
            return observation;
        }

        var parameters = new Dictionary<string, string>(spec.Parameters, StringComparer.Ordinal);
        parameters.Remove(TargetReplacementStartedAtParameterKey);
        return observation with { UpdatedDeployParameters = parameters };
    }

    private static DeployObservation WaitingForTargetReplacement(
        WorkflowOperationRecord operation,
        string? observedRevision,
        IReadOnlyDictionary<string, string> parametersWithReplacementStart)
        => new()
        {
            Status = WorkflowOperationStatus.Reconciling,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = observedRevision,
            Message = "ECS is replacing load balancer targets; waiting for the new targets' first health checks.",
            UpdatedDeployParameters = parametersWithReplacementStart
        };

    private static DateTimeOffset? ReadTargetReplacementStartedAt(IReadOnlyDictionary<string, string> parameters)
        => parameters.TryGetValue(TargetReplacementStartedAtParameterKey, out var raw) &&
           DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var startedAt)
            ? startedAt
            : null;
}
