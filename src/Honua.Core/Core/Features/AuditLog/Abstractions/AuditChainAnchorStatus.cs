// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AuditLog.Abstractions;

// Whether verification compared the log with the head kept outside the database.
public enum AuditChainAnchorStatus
{
    NotConfigured = 0,

    NotPublished = 1,

    Checked = 2,

    Rejected = 3,

    Unavailable = 4,
}
