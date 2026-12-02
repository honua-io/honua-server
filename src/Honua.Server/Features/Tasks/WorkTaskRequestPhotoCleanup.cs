// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Features.Tasks;

internal sealed class WorkTaskRequestPhotoCleanup(IWorkTaskRequestPhotoStore photos, ICloudFileStorage storage)
{
    public Task<int> RunAsync(CancellationToken cancellationToken)
        => TaskEvidenceCleanup.RunAsync(
            storage,
            (async ct => [.. (await photos.ScheduleCleanupAsync(ct).ConfigureAwait(false))
                .Select(static item => new ExpiredTaskBlob(item.PhotoId, item.BlobKey))],
             photos.MarkCleanedAsync),
            cancellationToken);
}
