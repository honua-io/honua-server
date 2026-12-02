// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Features.Tasks;

internal sealed class WorkTaskRequestPhotoCleanup(IWorkTaskRequestPhotoStore photos, ICloudFileStorage storage)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var expired = await photos.ScheduleCleanupAsync(cancellationToken).ConfigureAwait(false);
        var removed = 0;
        foreach (var photo in expired)
        {
            if (await storage.DeleteAsync(photo.BlobKey, cancellationToken).ConfigureAwait(false))
            {
                await photos.MarkCleanedAsync(photo.PhotoId, cancellationToken).ConfigureAwait(false);
                removed++;
            }
            else if (!await storage.ExistsAsync(photo.BlobKey, cancellationToken).ConfigureAwait(false))
            {
                await photos.MarkCleanedAsync(photo.PhotoId, cancellationToken).ConfigureAwait(false);
            }
        }

        return removed;
    }
}
