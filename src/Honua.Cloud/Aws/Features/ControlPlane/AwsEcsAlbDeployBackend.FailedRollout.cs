// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class AwsEcsAlbDeployBackend
{
    // The ECS deployment circuit breaker can make a deployment of the prior revision PRIMARY,
    // which leaves the failure on a deployment with another status.
    private static bool HasFailedRollout(AwsEcsServiceState service, string candidateRevision)
    {
        var primary = PrimaryDeployment(service);
        var candidateIsPrimary = string.Equals(primary?.TaskDefinitionArn, candidateRevision, StringComparison.Ordinal);
        return candidateIsPrimary
            ? IsFailed(primary!)
            : service.Deployments.Any(deployment => IsFailed(deployment) &&
                string.Equals(deployment.TaskDefinitionArn, candidateRevision, StringComparison.Ordinal));
    }

    private static DeployObservation FailedRolloutObservation(WorkflowOperationRecord operation, AwsEcsServiceState service)
        => new()
        {
            Status = WorkflowOperationStatus.Reconciling,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = PrimaryDeployment(service)?.TaskDefinitionArn ?? service.TaskDefinitionArn,
            RollbackRecommended = true,
            Message = "ECS rollout failed before the service reached steady state; rollback is required."
        };

    private static DeployObservation StableRollbackInProgress(WorkflowOperationRecord operation, AwsEcsServiceState stable)
        => new()
        {
            Status = WorkflowOperationStatus.RollbackRequested,
            ProviderOperationId = operation.ProviderOperationId,
            ObservedRevision = stable.TaskDefinitionArn,
            Message = $"The stable service '{stable.ServiceName}' is still rolling back to the prior revision."
        };

    private static AwsEcsDeploymentState? PrimaryDeployment(AwsEcsServiceState service)
        => service.Deployments.FirstOrDefault(deployment =>
            string.Equals(deployment.Status, "PRIMARY", StringComparison.OrdinalIgnoreCase));

    private static bool IsFailed(AwsEcsDeploymentState deployment)
        => string.Equals(deployment.RolloutState, "FAILED", StringComparison.OrdinalIgnoreCase);
}
