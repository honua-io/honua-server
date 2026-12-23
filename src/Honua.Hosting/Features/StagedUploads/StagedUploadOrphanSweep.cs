// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Hosting;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

// Removes session folders that no row names, such as a late write that landed after its row was purged.
// A folder is touched only after it has been unchanged for the tombstone retention, so a write still in
// flight for a new session is never removed underneath it.
internal sealed class StagedUploadOrphanSweep(
    IStagedUploadCleanupStore cleanups,
    IStagedContentInventory inventory,
    IStagedContentStore content,
    IOptions<StagedUploadOptions> options,
    ILogger<StagedUploadOrphanSweep> logger) : IPeriodicMaintenance
{
    private const int BatchSize = 500;

    private readonly StagedUploadSweepGuard _guard = new(logger);

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var candidates = await inventory.ListSessionsUnchangedForAsync(options.Value.TombstoneRetention, cancellationToken)
            .ConfigureAwait(false);
        foreach (var batch in candidates.Chunk(BatchSize))
        {
            foreach (var sessionId in await cleanups.ListUnknownSessionsAsync(batch, cancellationToken).ConfigureAwait(false))
            {
                await _guard.RunAsync(
                    new StagedUploadSweepItem(StagedUploadCleanupKind.OrphanFolder, sessionId),
                    () => content.DeleteAllAsync(sessionId, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
