// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Features.Security.Abstractions;

public interface ISecureConnectionResolver
{
    Task<string> ResolveConnectionStringAsync(string connectionName, CancellationToken cancellationToken = default);

    Task<string> ResolveConnectionStringAsync(Guid connectionId, CancellationToken cancellationToken = default);

    Task<string> ResolvePrivateSqlServerSecretAsync(DataConnection binding, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Private SQL Server credentials are unavailable.");

    Task<bool> TestConnectionHealthAsync(string connectionName, CancellationToken cancellationToken = default);

    async Task<ConnectionTestOutcome> DiagnoseConnectionAsync(string connectionName, CancellationToken cancellationToken = default)
        => await TestConnectionHealthAsync(connectionName, cancellationToken).ConfigureAwait(false)
            ? ConnectionTestOutcome.Healthy
            : ConnectionTestOutcome.Failed(ConnectionFailureReason.Unknown);

    Task<IReadOnlyList<string>> GetAvailableConnectionsAsync(CancellationToken cancellationToken = default);
}
