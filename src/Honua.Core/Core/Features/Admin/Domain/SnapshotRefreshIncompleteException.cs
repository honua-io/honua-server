// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Domain;

// A refresh that failed partway: Committed names the Layers that already serve the new rows,
// so callers drop their cached responses before reporting the failure.
public sealed class SnapshotRefreshIncompleteException : Exception
{
    public SnapshotRefreshIncompleteException(
        string message, IReadOnlyList<MaterializedFeatureRefreshResult> committed, Exception innerException)
        : base(message, innerException)
    {
        ArgumentNullException.ThrowIfNull(committed);
        Committed = committed;
    }

    public IReadOnlyList<MaterializedFeatureRefreshResult> Committed { get; }

    public static SnapshotRefreshIncompleteException ForFailures(
        IReadOnlyList<MaterializedFeatureRefreshResult> committed, IReadOnlyList<Exception> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);
        var cause = failures.Count == 1 ? failures[0] : new AggregateException(failures);
        return new(
            $"The refresh of {failures.Count} published Layer(s) failed; {committed.Count} Layer(s) already serve the new rows.",
            committed,
            cause);
    }
}
