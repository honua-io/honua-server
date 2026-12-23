// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Core.Features.Infrastructure.Abstractions;

public interface IUploadProgressStore
{
    Task SetProgressAsync(string uploadId, UploadProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default);

    // The status check and the write are atomic. False when the stored upload has already ended and was left as it is.
    Task<bool> TrySetUnlessEndedAsync(UploadProgress progress, TimeSpan ttl, CancellationToken cancellationToken = default);

    Task<UploadProgress?> GetProgressAsync(string uploadId, CancellationToken cancellationToken = default);

    Task DeleteProgressAsync(string uploadId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetActiveUploadIdsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UploadProgress>> GetActiveUploadsAsync(CancellationToken cancellationToken = default);
}
