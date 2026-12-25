// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.Operations.Status;

// The active deploy list holds no finished deploys and no deploys parked for manual intervention.
internal sealed class DeployHistoryReader(IWorkflowOperationStore store)
{
    private const int PageSize = 200;
    private const int MaxParkedPages = 5;

    // A later deploy of the same target resolves a parked one, so only the newest parked deploy of a target can still wait.
    public async Task<int> CountParkedAsync(CancellationToken cancellationToken)
    {
        var parked = await ReadParkedAsync(cancellationToken).ConfigureAwait(false);
        var newestPerTarget = parked
            .GroupBy(static operation => operation.Deploy?.TargetId ?? operation.OperationId, StringComparer.Ordinal)
            .Select(static operations => operations.MaxBy(static operation => operation.CreatedAt)!);
        var waiting = 0;
        foreach (var operation in newestPerTarget)
        {
            if (await store.HasLaterDeployOfTargetAsync(operation, cancellationToken).ConfigureAwait(false) != true)
            {
                waiting++;
            }
        }

        return waiting;
    }

    public async Task<WorkflowOperationStatus?> ReadLastOutcomeAsync(CancellationToken cancellationToken)
    {
        var recent = await store.QueryAsync(
            new WorkflowOperationQuery { Kind = WorkflowOperationKind.Deploy, PageSize = PageSize },
            cancellationToken).ConfigureAwait(false);
        return recent.Items
            .Where(static operation => IsFinished(operation.Status))
            .MaxBy(static operation => operation.CompletedAt ?? operation.UpdatedAt)?.Status;
    }

    private async Task<List<WorkflowOperationRecord>> ReadParkedAsync(CancellationToken cancellationToken)
    {
        var parked = new List<WorkflowOperationRecord>();
        var hasMore = true;
        for (var page = 1; hasMore && page <= MaxParkedPages; page++)
        {
            var read = await store.QueryAsync(
                new WorkflowOperationQuery
                {
                    Kind = WorkflowOperationKind.Deploy,
                    Status = WorkflowOperationStatus.ManualInterventionRequired,
                    Page = page,
                    PageSize = PageSize
                },
                cancellationToken).ConfigureAwait(false);
            parked.AddRange(read.Items);
            hasMore = read.HasMore;
        }

        return parked;
    }

    private static bool IsFinished(WorkflowOperationStatus status)
        => status is WorkflowOperationStatus.Succeeded
            or WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.RolledBack
            or WorkflowOperationStatus.ManualInterventionRequired;
}
