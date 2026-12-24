// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal sealed partial class AwsEcsAlbDeployBackend
{
    public Task EnsurePreparationAdmittedAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken)
        => EnsureAlarmAdmissionAsync(
            operation.Deploy ?? throw new InvalidOperationException("Deploy metadata is missing."), cancellationToken);

    // Once the service runs the candidate there is nothing left to refuse; the operation moves on so the candidate is observed.
    private async Task EnsureActivationAdmittedAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureAlarmAdmissionAsync(operation.Deploy!, cancellationToken).ConfigureAwait(false);
        }
        catch (DeployAdmissionBlockedException) when (ReleaseImageDigest.IsEcsTaskDefinitionArn(operation.ProviderOperationId))
        {
            var target = ResolveTarget(operation.Deploy!);
            var service = await EcsClient.DescribeServiceAsync(target.Cluster!, target.CanaryService!, target.Region, cancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(service.TaskDefinitionArn, operation.ProviderOperationId, StringComparison.Ordinal))
            {
                throw;
            }
        }
    }

    private async Task EnsureAlarmAdmissionAsync(DeployOperationSpec spec, CancellationToken cancellationToken)
    {
        if (AlarmAdmission is not null &&
            await AlarmAdmission.GetBlockingReasonAsync(spec.TargetId, cancellationToken).ConfigureAwait(false) is { } reason)
        {
            throw new DeployAdmissionBlockedException(reason, DeployAdmissionHoldReason.DeploymentAlarm);
        }
    }
}
