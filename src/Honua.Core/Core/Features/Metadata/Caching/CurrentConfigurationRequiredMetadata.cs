// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Caching;

// Endpoint metadata for a read whose answer is an access decision that a change on another task can withdraw,
// such as resolving a shared-link token. Such a request reads the current configuration generation first,
// so a revocation committed on any task applies to the next request instead of after this task's next poll.
public sealed class CurrentConfigurationRequiredMetadata
{
    private CurrentConfigurationRequiredMetadata()
    {
    }

    public static CurrentConfigurationRequiredMetadata Instance { get; } = new();
}
