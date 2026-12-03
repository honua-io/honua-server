// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Metadata;

// Writes that join a caller's transaction, so the caller's rows and the catalog commit together.
internal sealed partial class PostgresMetadataV2GraphStore
{
    public async Task<bool> CanParticipateInTransactionAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("Transaction is no longer bound to a connection.");

        var storeIdentity = await ResolveStoreDatabaseIdentityAsync(cancellationToken).ConfigureAwait(false);
        var callerIdentity = await ReadDatabaseIdentityAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (storeIdentity != callerIdentity)
        {
            return false;
        }

        await using var tableCheck = new NpgsqlCommand("SELECT to_regclass(@table) IS NOT NULL", connection, transaction);
        tableCheck.Parameters.AddWithValue("@table", _currentTable);
        return (bool)(await tableCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
    }

    public async Task<MetadataV2GraphSnapshot?> TryGetPersistedCurrentAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("Transaction is no longer bound to a connection.");
        await VerifySchemaFloorAsync(connection, cancellationToken).ConfigureAwait(false);
        return await TryLoadCurrentCoreAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MetadataV2GraphSnapshot> SaveInTransactionAsync(
        NpgsqlTransaction transaction,
        MetadataV2GraphWrite write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(write);
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("Transaction is no longer bound to a connection.");
        await VerifySchemaFloorAsync(connection, cancellationToken).ConfigureAwait(false);
        return await SaveInTransactionCoreAsync(transaction, write, cancellationToken).ConfigureAwait(false);
    }

    public async Task NotifyTransactionCommittedAsync(
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _cachedCurrent = snapshot;
        _cacheInvalidator?.Invalidate(_environment);
        await NotifyGenerationRefresherAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<MetadataV2GraphSnapshot> SaveInTransactionCoreAsync(
        NpgsqlTransaction transaction,
        MetadataV2GraphWrite write,
        CancellationToken cancellationToken)
    {
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("Transaction is no longer bound to a connection.");

        var graph = RepairedAndValidated(write.Graph);

        // Lock before reading metadata_v2_current. FOR UPDATE cannot lock an absent bootstrap
        // row, so the advisory lock is the authoritative serialization seam for both bootstrap
        // and established environments. Every publisher uses this lock/order before touching
        // the current pointer, preventing revision-1 overwrite and cross-writer deadlocks.
        await AcquireEnvironmentWriteLockAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (write.ExpectedEtag is { } expectedEtag)
        {
            var actualEtag = await ReadWriteBaseEtagAsync(transaction, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualEtag, expectedEtag, StringComparison.Ordinal))
            {
                throw new MetadataV2GraphConcurrencyException(
                    $"Metadata v2 etag mismatch for environment '{_environment}': expected {expectedEtag} but found {actualEtag ?? "<none>"}.",
                    expectedEtag,
                    actualEtag);
            }
        }

        try
        {
            return await PublishGraphAsync(transaction, graph, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsGlobalIdIntegrityFailure(ex))
        {
            throw new MetadataV2GlobalIdIntegrityException(ex);
        }
    }

    private static MetadataV2Graph RepairedAndValidated(MetadataV2Graph graph)
    {
        var repaired = MetadataV2EditingConsistency.RepairCanModify(graph);
        var validation = MetadataV2GraphValidator.Validate(repaired);
        return validation.IsValid
            ? repaired
            : throw new InvalidDataException(
                $"Metadata v2 graph failed validation: {string.Join("; ", validation.Errors)}");
    }

    // The ETag a writer must have read: the active snapshot's, or before the first save the one
    // synthesized from the V1 catalog, or the empty catalog's.
    private async Task<string?> ReadWriteBaseEtagAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        var current = await ReadCurrentStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (current is { } state)
        {
            return state.Etag;
        }

        var compat = await HasV1CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false)
            ? await TryBuildCompatSnapshotFromV1CatalogAsync(connection, transaction, cancellationToken).ConfigureAwait(false)
            : null;
        return compat?.Etag ?? BuildEmptySnapshot().Etag;
    }

    private async Task<DatabaseIdentity> ResolveStoreDatabaseIdentityAsync(CancellationToken cancellationToken)
    {
        if (_databaseIdentity is { } cached)
        {
            return cached;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var identity = await ReadDatabaseIdentityAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
        _databaseIdentity = identity;
        return identity;
    }

    private static async Task<DatabaseIdentity> ReadDatabaseIdentityAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT database.oid::bigint, pg_postmaster_start_time()
            FROM pg_database AS database
            WHERE database.datname = current_database();
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Unable to resolve current PostgreSQL database identity.");
        }

        return new DatabaseIdentity(reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private readonly record struct DatabaseIdentity(long DatabaseOid, DateTimeOffset PostmasterStartTime);
}
