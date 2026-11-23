// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Features.Security.Abstractions;

public interface ISecureConnectionRegistry
{
    Task<DataConnection> CreateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default);

    Task RegisterConnectionAsync(DataConnection connection);

    Task<DataConnection?> GetConnectionAsync(string connectionId);

    Task<DataConnection?> GetConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default);

    Task<IEnumerable<DataConnection>> GetAllConnectionsAsync();

    Task<bool> RemoveConnectionAsync(string connectionId);

    Task<bool> DeleteConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default);

    // Deletes only when countBoundLayers reports no bound layer. A store that can serialise this against a
    // concurrent layer publish holds that lock across the count and the delete; this default runs them back to back.
    async Task<ConnectionDeleteOutcome> DeleteUnboundConnectionAsync(
        Guid connectionId,
        Func<CancellationToken, Task<int>> countBoundLayers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(countBoundLayers);
        var boundLayers = await countBoundLayers(cancellationToken).ConfigureAwait(false);
        if (boundLayers > 0)
        {
            return new ConnectionDeleteOutcome(ConnectionDeleteStatus.InUse, boundLayers);
        }

        return await DeleteConnectionAsync(connectionId, cancellationToken).ConfigureAwait(false)
            ? new ConnectionDeleteOutcome(ConnectionDeleteStatus.Deleted)
            : new ConnectionDeleteOutcome(ConnectionDeleteStatus.NotFound);
    }

    // Held by a layer publish from before it writes its storage binding until it has committed, so a
    // guarded delete cannot run in between. Null means the connection is not registered.
    // A store without row locks hands out a lease that holds nothing.
    Task<IAsyncDisposable?> AcquirePublishLeaseAsync(Guid connectionId, CancellationToken cancellationToken = default)
        => Task.FromResult<IAsyncDisposable?>(ConnectionPublishLease.None);

    Task<Dictionary<string, ConnectionHealthStatus>> TestAllConnectionsAsync();

    Task<DataConnection?> GetConnectionByNameAsync(string connectionName, CancellationToken cancellationToken = default);

    Task<DataConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken);

    Task UpdateHealthStatusAsync(string connectionId, bool isHealthy, CancellationToken cancellationToken = default);

    Task<IEnumerable<DataConnection>> GetActiveConnectionsAsync(CancellationToken cancellationToken = default);

    Task<DataConnection> UpdateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default);
}
