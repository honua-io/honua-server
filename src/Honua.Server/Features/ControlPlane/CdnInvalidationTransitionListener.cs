// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.SharedCaching;

namespace Honua.ControlPlane;

// After a release is promoted or rolled back the CDN may hold the other release's responses. The operation is already terminal when this runs, so a failed invalidation is recorded on it and cannot block it.
internal sealed class CdnInvalidationTransitionListener(
    CdnInvalidationService invalidation,
    IServiceProvider services) : IWorkflowOperationTransitionListener
{
    internal const string WarningPrefix = "CDN invalidation failed";
    private const int MaxTrackedTransitions = 4096;
    private const int MaxWarningWriteAttempts = 3;

    // One operation can be promoted and then rolled back; each changes what is served, and each is invalidated once.
    private readonly Lock _trackedGate = new();
    private readonly HashSet<(string OperationId, WorkflowOperationTransitionKind Kind)> _invalidated = [];
    private readonly Queue<(string OperationId, WorkflowOperationTransitionKind Kind)> _invalidatedOrder = [];

    public async Task OnTransitionAsync(WorkflowOperationTransition transition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (!ChangesWhatIsServed(transition) || !TryMarkInvalidated((transition.OperationId, transition.Kind)))
        {
            return;
        }

        var result = await invalidation.InvalidateNowAsync(
            CdnPaths.Everything, cancellationToken, CdnPurgeCause.Operation(transition.OperationId)).ConfigureAwait(false);
        if (result.Failed)
        {
            await RecordWarningAsync(transition.Operation, result, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool TryMarkInvalidated((string OperationId, WorkflowOperationTransitionKind Kind) key)
    {
        lock (_trackedGate)
        {
            if (!_invalidated.Add(key))
            {
                return false;
            }

            _invalidatedOrder.Enqueue(key);
            while (_invalidatedOrder.Count > MaxTrackedTransitions)
            {
                _invalidated.Remove(_invalidatedOrder.Dequeue());
            }

            return true;
        }
    }

    // A rollback that is only requested still serves the release being rolled back.
    private static bool ChangesWhatIsServed(WorkflowOperationTransition transition)
        => transition.Kind is WorkflowOperationTransitionKind.Promoted
           || transition.Operation.Status is WorkflowOperationStatus.RolledBack;

    // The store is resolved here because it is built from its listeners. Writing the warning raises this transition again, which the first-time check above ignores.
    private async Task RecordWarningAsync(
        WorkflowOperationRecord operation, CdnInvalidationResult result, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<IWorkflowOperationStore>();
        var warning = $"{WarningPrefix} ({result.Detail}); cached responses expire with their lifetime, or purge the CDN.";
        var current = operation;
        for (var attempt = 0; attempt < MaxWarningWriteAttempts; attempt++)
        {
            if (current.Warnings.Contains(warning, StringComparer.Ordinal))
            {
                return;
            }

            if (await store.TrySetAsync(
                    current with { Warnings = [.. current.Warnings, warning] },
                    cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var latest = await store.GetAsync(operation.OperationId, cancellationToken).ConfigureAwait(false);
            if (latest is null)
            {
                return;
            }

            current = latest;
        }
    }
}
