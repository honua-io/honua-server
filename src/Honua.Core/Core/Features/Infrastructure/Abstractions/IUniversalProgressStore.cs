// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Core.Features.Infrastructure.Abstractions;

public interface IUniversalProgressStore
{
    Task SetProgressAsync(string operationId, IOperationProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default);

    // The status check and the write are atomic, so a cancellation cannot overwrite a terminal state that landed at the same time.
    Task<ProgressCompareAndSetResult> TrySetProgressAsync(OperationProgressWrite write, OperationStatus expectedStatus, CancellationToken cancellationToken = default);

    // A null expected snapshot creates only when absent. A store that cannot compare the whole snapshot must refuse the write instead of falling back to a status check.
    Task<ProgressCompareAndSetResult> TryReplaceProgressAsync(OperationProgressWrite write, IOperationProgress? expectedProgress, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Atomic progress snapshot comparison is required.");

    Task<TProgress?> GetProgressAsync<TProgress>(string operationId, CancellationToken cancellationToken = default)
        where TProgress : class, IOperationProgress;

    Task<IOperationProgress?> GetProgressAsync(string operationId, CancellationToken cancellationToken = default);

    // Preserve the unreadable record for status reads while removing it from recovery and shared listings.
    Task QuarantineProgressAsync(string operationId, OperationType operationType, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Progress quarantine is required for unreadable persisted records.");

    Task DeleteProgressAsync(string operationId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetActiveOperationIdsAsync(OperationType? operationType = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TProgress>> GetActiveOperationsAsync<TProgress>(OperationType operationType, CancellationToken cancellationToken = default)
        where TProgress : class, IOperationProgress;
}

public sealed record OperationProgressWrite(string OperationId, IOperationProgress Progress, TimeSpan? Ttl = null)
{
    // The store must lock and validate this execution attempt in the same transaction as the write.
    public ProgressExecutionFence? ExecutionFence { get; init; }

    // The store must check, in the same transaction as the write, that this claim still holds its unexpired lease.
    public LeaseClaim? LeaseFence { get; init; }
}

public sealed record ProgressExecutionFence(string WorkerId, int AttemptCount);
