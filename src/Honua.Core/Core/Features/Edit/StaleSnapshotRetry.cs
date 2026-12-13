// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.Edit;

// An update guarded by its own read snapshot fails its precondition when another writer commits
// first. With nothing committed, the protocol re-reads, merges, validates and writes again, so the
// last unconditional writer wins. Callers decide which batches are eligible; never a caller-supplied
// precondition or a batch that also adds or deletes.
public static class StaleSnapshotRetry
{
    private const int MaxAttempts = 16;

    private static readonly TimeSpan BackoffStep = TimeSpan.FromMilliseconds(5);

    public static bool ShouldRetry(int attempt, FeatureEditResult result)
        => attempt < MaxAttempts
            && !result.MayHaveCommitted
            && EditOperationResult.AnyPreconditionFailure(result.UpdateResults);

    public static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
        => Task.Delay(BackoffStep * attempt, cancellationToken);
}
