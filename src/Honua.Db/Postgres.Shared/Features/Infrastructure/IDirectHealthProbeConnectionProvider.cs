// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal readonly record struct DirectHealthProbeLease(
    DbConnection Connection,
    Action? OnProbeSucceeded) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}

internal interface IDirectHealthProbeConnectionProvider
{
    Task<DirectHealthProbeLease> OpenHealthProbeConnectionAsync(CancellationToken cancellationToken = default);
}
