// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;

namespace Honua.Db.Postgres.Features.Infrastructure;

// Opens connections for the small policy and registration lookups that precede a feature read.
// They are admitted by the same gate as any other connection. Feature reads must not use this.
internal interface ILookupConnectionProvider
{
    Task<DbConnection> OpenLookupConnectionAsync(CancellationToken cancellationToken = default);
}
