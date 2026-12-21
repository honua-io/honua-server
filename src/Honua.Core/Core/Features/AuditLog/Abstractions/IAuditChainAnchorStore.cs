// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AuditLog.Abstractions;

// Keeps the last verified chain head outside the database. ReadAsync returns null when no head was published and
// throws InvalidDataException when the stored document is not an anchor.
public interface IAuditChainAnchorStore
{
    Task<AuditChainAnchor?> ReadAsync(CancellationToken cancellationToken = default);

    // Returns false, and keeps the stored head, when the stored head is further along the chain than this one.
    Task<bool> WriteAsync(AuditChainAnchor anchor, CancellationToken cancellationToken = default);
}
