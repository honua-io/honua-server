// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// Lets a read reuse the pool of a stored credential that the key service unwrapped moments
// ago (Limits:Connections:CredentialUnwrapReuseSeconds, 5 by default, 0 turns it off). Only a digest of
// the stored ciphertext is compared: the credential itself stays where it already is, in
// the pool, and is never copied into a second cache.
internal sealed partial class PostgresStorageMappedFeatureReader
{
    // Set when this reader unwrapped the credential itself. The next open marks the pool with it.
    private StrongBox<UnwrapMark>? _freshUnwrap;

    // Identifies the stored ciphertext this reader would unwrap. Null when the connection is
    // not an active, identified, encrypted registration, so the usual resolution decides.
    private string? StoredCredentialStamp()
    {
        if (_connection is not { IsActive: true } connection
            || _boundConnectionProvider is null
            || _connectionEncryptionService is null
            || string.IsNullOrWhiteSpace(connection.Id)
            || connection.EncryptedConnectionString.Length == 0
            || (!connection.IsEncrypted && !string.IsNullOrWhiteSpace(connection.ConnectionString)))
        {
            return null;
        }

        var digest = Convert.ToHexString(SHA256.HashData(connection.EncryptedConnectionString));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{connection.TenantId}|{connection.Id}|{connection.ConnectionId:N}|{connection.UpdatedAt.Ticks}|{connection.EncryptionKeyVersion}|{digest}");
    }

    // Taken before the key service is asked: the reuse window runs from here.
    private UnwrapMark? BeginUnwrap()
        => StoredCredentialStamp() is { } stamp
            ? new UnwrapMark(stamp, _boundConnectionProvider!.UnwrapClock())
            : null;

    // The registration is mutable. Record the unwrap only when the ciphertext read before the
    // key service call is still the stored one, so a rotation in between is never marked.
    private void RememberUnwrap(UnwrapMark? begun)
        => _freshUnwrap = begun is { } mark
            && string.Equals(mark.Stamp, StoredCredentialStamp(), StringComparison.Ordinal)
                ? new StrongBox<UnwrapMark>(mark)
                : null;

    private async Task<NpgsqlConnectionLease?> TryOpenRecentlyUnwrappedAsync(CancellationToken cancellationToken)
    {
        if (_resolvedBoundConnectionString is not null || StoredCredentialStamp() is not { } stamp)
        {
            return null;
        }

        return await _boundConnectionProvider!
            .TryOpenUnwrappedAsync(new BoundUnwrap(_connection!.Id, new UnwrapMark(stamp, default)), cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<NpgsqlConnectionLease> OpenBoundConnectionAsync(
        string connectionString, CancellationToken cancellationToken)
    {
        var fresh = Interlocked.Exchange(ref _freshUnwrap, null);
        return fresh is null
            ? _boundConnectionProvider!.OpenConnectionAsync(_connection!.Id, connectionString, cancellationToken)
            : _boundConnectionProvider!.OpenUnwrappedAsync(
                new BoundUnwrap(_connection!.Id, fresh.Value), connectionString, cancellationToken);
    }
}
