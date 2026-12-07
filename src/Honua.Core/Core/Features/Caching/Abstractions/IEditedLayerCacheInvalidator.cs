// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Caching.Abstractions;

// Clears the server's cached responses for a storage layer whose rows changed and purges its CDN paths.
public interface IEditedLayerCacheInvalidator
{
    Task InvalidateEditedStorageLayerAsync(int storageLayerId, CancellationToken cancellationToken);
}
