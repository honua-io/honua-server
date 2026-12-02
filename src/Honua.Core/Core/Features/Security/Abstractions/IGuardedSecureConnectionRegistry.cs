// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Security.Abstractions;

/// <summary>
/// Outcome of an atomic, lock-guarded secure connection deletion attempt.
/// </summary>
/// <param name="Deleted">Whether the connection row was removed.</param>
/// <param name="BoundLayerCount">Number of active published layers referencing the connection when deletion was refused.</param>
public readonly record struct SecureConnectionDeleteResult(bool Deleted, int BoundLayerCount);

/// <summary>
/// Deletes a secure connection while holding a row lock across the bound-layer check so
/// concurrent layer publishes cannot bind a layer to a connection being deleted.
/// </summary>
public interface IGuardedSecureConnectionRegistry
{
    /// <summary>
    /// Locks the connection row, verifies no active metadata storage binding references it,
    /// and deletes the row within the same transaction.
    /// </summary>
    /// <param name="connectionId">Identifier of the connection to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The deletion outcome, including any bound-layer count that blocked deletion.</returns>
    Task<SecureConnectionDeleteResult> DeleteConnectionIfUnusedAsync(
        Guid connectionId,
        CancellationToken cancellationToken = default);
}
