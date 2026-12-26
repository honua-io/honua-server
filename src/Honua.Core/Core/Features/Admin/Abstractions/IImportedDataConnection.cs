// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Abstractions;

// The built-in connection to the server's own database, where imported tables are stored.
public interface IImportedDataConnection
{
    // Creates the connection when it is missing. Null when this server's database cannot be represented.
    Task<Guid?> EnsureConnectionIdAsync(CancellationToken cancellationToken);

    // Returns the server's current normalized connection string, or null when it cannot be resolved.
    Task<string?> ResolveConnectionStringAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}
