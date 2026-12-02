// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Security.Abstractions;

public enum SecureConnectionDeleteStatus
{
    Deleted,
    NotFound,
    InUse
}

public readonly record struct SecureConnectionDeleteResult(
    SecureConnectionDeleteStatus Status,
    int BoundLayerCount = 0);

public interface IGuardedSecureConnectionRegistry
{
    Task<SecureConnectionDeleteResult> DeleteConnectionIfUnusedAsync(
        Guid connectionId,
        Func<CancellationToken, Task<int>>? countBoundLayersAsync = null,
        CancellationToken cancellationToken = default);
}
