// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Core.Features.ControlPlane.Abstractions;

public readonly record struct StuckJobRequeueRequest(
    string OperationId,
    long ExpectedVersion,
    OperationPriority Priority = OperationPriority.Normal);

[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Queue accurately describes the durable job distribution primitive")]
public interface IJobQueue
{
    Task EnqueueAsync(
        string operationId,
        OperationPriority priority = OperationPriority.Normal,
        CancellationToken cancellationToken = default);

    Task<string?> TryClaimAsync(
        string workerId,
        IReadOnlySet<ExecutionJobKind>? acceptedKinds = null,
        IReadOnlySet<string>? acceptedRuntimeProfiles = null,
        CancellationToken cancellationToken = default);

    Task RequeueAsync(
        string operationId,
        OperationPriority priority = OperationPriority.Normal,
        TimeSpan? visibleAfter = null,
        CancellationToken cancellationToken = default);

    Task<bool> TryRequeueIfStuckAsync(
        StuckJobRequeueRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task RemoveAsync(
        string operationId,
        CancellationToken cancellationToken = default);

    Task<long> GetQueueDepthAsync(CancellationToken cancellationToken = default);
}
