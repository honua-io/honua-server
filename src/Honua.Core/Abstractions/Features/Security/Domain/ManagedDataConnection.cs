// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Security.Domain;

/// <summary>Identity of the server's deployment-configured import database.</summary>
public static class ManagedDataConnection
{
    /// <summary>Stable identity used by import receipts and published layers.</summary>
    public static readonly Guid ConnectionId = new("61cdcb2b-a306-4af2-88e9-fb5c5368f4a8");

    /// <summary>Reserved connection name.</summary>
    public const string Name = "honua-managed";
}
