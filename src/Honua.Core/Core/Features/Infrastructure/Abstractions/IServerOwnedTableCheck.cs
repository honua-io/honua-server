// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;

namespace Honua.Core.Features.Infrastructure.Abstractions;

public sealed record DatabaseTableName(string Schema, string Table);

// Server-owned tables hold the server's own storage: they are never offered or accepted as a
// customer source or write target, wherever a connection reaches them.
public interface IServerOwnedTableCheck
{
    Task<bool> IsServerOwnedAsync(DbConnection connection, DatabaseTableName table, CancellationToken cancellationToken);
}
