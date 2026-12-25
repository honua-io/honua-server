// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Core.Features.ControlPlane.Abstractions;

public enum CoordinatedStepOutcome
{
    Pending,

    Succeeded,

    RolledBack,

    Failed,

    // Serving, but its own post-activation observation window can still roll it back.
    Observing
}

public sealed record CoordinatedStepResult
{
    public required CoordinatedStepOutcome Outcome { get; init; }

    public string? ChildOperationId { get; init; }

    public string? Detail { get; init; }

    public string? ObservedRevision { get; init; }

    public string? ExpectedRevision { get; init; }

    // The rollout was withdrawn before it reached the provider, so the prior revision was never replaced.
    public bool WithdrawnBeforeSubmission { get; init; }

    // The child had already ended without a rollback, so it did not record the request.
    public bool RollbackRefused { get; init; }
}

public interface ICoordinatedContainerStepExecutor
{
    Task<CoordinatedStepResult> StartAsync(
        CoordinatedReleaseContext context,
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default);

    Task<CoordinatedStepResult> ObserveAsync(
        string childOperationId,
        CancellationToken cancellationToken = default);

    Task<CoordinatedStepResult> RollbackAsync(
        string childOperationId,
        CancellationToken cancellationToken = default);
}

public interface ICoordinatedMetadataStepExecutor
{
    Task<CoordinatedStepResult> StartAsync(
        CoordinatedReleaseContext context,
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default);

    Task<CoordinatedStepResult> ObserveAsync(
        string childOperationId,
        CancellationToken cancellationToken = default);

    Task RollbackAsync(
        string childOperationId,
        CancellationToken cancellationToken = default);
}

public interface ICoordinatedReleaseReconciler
{
    Task ReconcileCoordinatedReleaseAsync(
        string operationId,
        CancellationToken cancellationToken = default);
}
