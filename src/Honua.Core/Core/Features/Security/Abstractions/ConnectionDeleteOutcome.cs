// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Security.Abstractions;

public enum ConnectionDeleteStatus
{
    NotFound,
    InUse,
    Deleted
}

// BoundLayers is set only when the delete was refused.
public readonly record struct ConnectionDeleteOutcome(ConnectionDeleteStatus Status, int BoundLayers = 0);
