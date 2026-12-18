// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AuditLog.Abstractions;

// Probes persistent audit storage to determine whether keyed hash-chain rows already exist.
public interface IAuditChainKeyStateProbe
{
    Task<bool> HasKeyedRowsAsync(CancellationToken cancellationToken = default);
}
