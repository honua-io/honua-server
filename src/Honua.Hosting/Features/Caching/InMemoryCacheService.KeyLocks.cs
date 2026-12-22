// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Coordination;

namespace Honua.Infrastructure.Caching;

internal sealed partial class InMemoryCacheService
{
    private readonly KeyedAsyncLock _keyLocks = new();

    private ValueTask<IDisposable> AcquireKeyLockAsync(string key, CancellationToken cancellationToken)
        => _keyLocks.AcquireAsync(key, cancellationToken);
}
