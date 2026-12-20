// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AuditLog.Abstractions;

// The newest numbered row of a verified chain.
public sealed record AuditChainHead(long Sequence, long AuditId, string EntryHash);
