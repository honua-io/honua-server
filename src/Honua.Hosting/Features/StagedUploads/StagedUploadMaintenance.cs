// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Hosting;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

// Files are always deleted before the row that names them forgets them, so a crash at any step
// leaves work the next sweep repeats. Cleanup starts from rows and never lists the storage root.
internal sealed class StagedUploadMaintenance(
    IStagedUploadCleanupStore cleanups, IStagedContentStore content, IOptions<StagedUploadOptions> options) : IPeriodicMaintenance
{
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await cleanups.ExpireDueAsync(options.Value.TombstoneRetention, cancellationToken).ConfigureAwait(false);
        foreach (var cleanup in await cleanups.ListPendingCleanupAsync(cancellationToken).ConfigureAwait(false))
        {
            await ContinueAfterStorageFailureAsync(() => CleanAsync(cleanup, cancellationToken)).ConfigureAwait(false);
        }

        // Deleting again removes files from writes that were still in flight at the first cleanup.
        foreach (var sessionId in await cleanups.ListPurgeableAsync(cancellationToken).ConfigureAwait(false))
        {
            await ContinueAfterStorageFailureAsync(() => PurgeAsync(sessionId, cancellationToken)).ConfigureAwait(false);
        }
    }

    private async Task CleanAsync(StagedUploadCleanup cleanup, CancellationToken cancellationToken)
    {
        if (cleanup.RetainedContentKey is { } retained)
        {
            await content.DeleteAllExceptAsync(cleanup.SessionId, retained, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await content.DeleteAllAsync(cleanup.SessionId, cancellationToken).ConfigureAwait(false);
        }

        await cleanups.MarkCleanedAsync(cleanup, cancellationToken).ConfigureAwait(false);
    }

    private async Task PurgeAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await content.DeleteAllAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await cleanups.PurgeAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ContinueAfterStorageFailureAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (StagedUploadException exception) when (exception.Failure == StagedUploadFailure.StorageUnavailable)
        {
            // The content store has logged the failure, and the row keeps the work for the next sweep.
        }
    }
}
