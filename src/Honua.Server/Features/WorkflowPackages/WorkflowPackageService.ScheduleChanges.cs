// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Server.Features.WorkflowPackages;

internal sealed partial class WorkflowPackageService
{
    private async Task<WorkflowPublication?> ChangePublicationAsync(
        string publicationId,
        Func<WorkflowPublication, CancellationToken, Task<WorkflowPublication?>> change,
        CancellationToken cancellationToken)
    {
        if (await store.GetPublicationAsync(publicationId, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return null;
        }

        await using var hold = await HoldScheduleChangesAsync(found.PackageId, cancellationToken).ConfigureAwait(false);
        var workToken = hold?.WorkToken ?? cancellationToken;
        if (await store.GetPublicationAsync(publicationId, workToken).ConfigureAwait(false) is not { } current)
        {
            return null;
        }

        // The id was deleted and published again from another package, which this hold does not cover.
        if (!string.Equals(current.PackageId, found.PackageId, StringComparison.Ordinal))
        {
            throw new WorkflowPublicationChangeInProgressException();
        }

        return await change(current, workToken).ConfigureAwait(false);
    }

    // A publication's status and its schedule are stored separately, so a change to both must not overlap another one.
    private async Task<ResourceHold?> HoldScheduleChangesAsync(string packageId, CancellationToken cancellationToken)
        => workflowDefinitionStore is null
            ? null
            : await workflowDefinitionStore.TryHoldScheduleChangesAsync(packageId, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkflowPublicationChangeInProgressException();

    // Each step removes only what this publish stored. The publication stays when its definition belongs to a
    // later activation, or when that cannot be ruled out.
    private async Task CompensateFailedSchedulePublishAsync(
        WorkflowPublication publication,
        WorkflowDefinition definition,
        Exception failure)
    {
        WorkflowPackageLog.ScheduleDefinitionPersistFailed(logger, publication.PublicationId, definition.WorkflowId, failure);
        try
        {
            if (!await workflowDefinitionStore!.TryReplaceAsync(definition, replacement: null, CancellationToken.None).ConfigureAwait(false)
                && await workflowDefinitionStore.GetAsync(definition.WorkflowId, CancellationToken.None).ConfigureAwait(false) is not null)
            {
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WorkflowPackageLog.ScheduleDefinitionPersistFailed(logger, publication.PublicationId, definition.WorkflowId, ex);
            return;
        }

        try
        {
            await store.TryUndoSavePublicationAsync(publication, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WorkflowPackageLog.ScheduleDefinitionPersistFailed(logger, publication.PublicationId, definition.WorkflowId, ex);
        }
    }
}
