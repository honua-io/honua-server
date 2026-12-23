// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Core.Features.ControlPlane.Abstractions;

// A backend that can finish a submission after the process that started it stopped.
public interface IResumableDeployBackend
{
    bool CanResumeSubmission(WorkflowOperationRecord operation);

    // Changes nothing at the provider. ObservedRevision is the revision a rollback restores; it is recorded before
    // StartAsync because afterwards the provider may only report the candidate. A Failed result refuses the deploy.
    Task<DeploySubmissionResult> PrepareSubmissionAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken);

    // Applies only the provider changes that the interrupted StartAsync did not make.
    Task<DeploySubmissionResult> ResumeSubmissionAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken);
}
