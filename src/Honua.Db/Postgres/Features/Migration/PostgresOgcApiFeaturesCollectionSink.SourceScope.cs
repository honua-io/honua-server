// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresOgcApiFeaturesCollectionSink
{
    public async Task<string?> GetLastScopeSignatureAsync(
        OgcApiFeaturesSinkTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var schemaName = CanonicalTargetSchema(target.Schema);
        AssertSafeIdentifier(target.Table, nameof(target.Table));

        var sql = $"""
            SELECT scope_signature
              FROM {ImportSourceScopes.QualifiedTable(schemaName)}
             WHERE table_name = @tableName
               AND EXISTS (SELECT 1 FROM {SqlIdentifier.QuoteIdentifier(schemaName)}.{SqlIdentifier.QuoteIdentifier(target.Table)});
            """;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("tableName", target.Table);
        try
        {
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    public async Task RecordScopeSignatureAsync(
        OgcApiFeaturesSinkTarget target,
        string scopeSignature,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(scopeSignature);
        var schemaName = CanonicalTargetSchema(target.Schema);
        AssertSafeIdentifier(target.Table, nameof(target.Table));

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var requested = new ImportSourceScope(target.Table, target.CollectionId, scopeSignature);
        var scopeTarget = new ScopeTarget(transaction, schemaName);
        var recorded = await InsertOrLockScopeAsync(scopeTarget, requested, cancellationToken).ConfigureAwait(false);
        if (!MayReplaceScope(recorded, requested, target)
            && await HoldsRowsAsync(scopeTarget, target.Table, cancellationToken).ConfigureAwait(false))
        {
            throw target.AcceptMovedSource
                ? OgcApiFeaturesTargetSourceConflictException.ForAnotherCollection(schemaName, target.Table)
                : new OgcApiFeaturesTargetSourceConflictException(schemaName, target.Table);
        }

        await ImportSourceScopes.RecordAsync(new ImportSourceScopeWrite(transaction, schemaName, requested), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct ScopeTarget(NpgsqlTransaction Transaction, string SchemaName);

    private static bool MayReplaceScope(ImportSourceScope recorded, ImportSourceScope requested, OgcApiFeaturesSinkTarget target)
    {
        var recordedKey = OgcApiFeaturesSourceScope.Parse(recorded.Signature).SourceKey;
        var sameCollection = string.Equals(recorded.Collection, requested.Collection, StringComparison.Ordinal);
        return recordedKey is null || target.AcceptMovedSource
            ? sameCollection
            : string.Equals(recordedKey, OgcApiFeaturesSourceScope.Parse(requested.Signature).SourceKey, StringComparison.Ordinal);
    }

    // Returns the record that is in effect, locked so that concurrent imports into one table decide in turn.
    private static async Task<ImportSourceScope> InsertOrLockScopeAsync(
        ScopeTarget scope, ImportSourceScope requested, CancellationToken cancellationToken)
    {
        var table = ImportSourceScopes.QualifiedTable(scope.SchemaName);
        var sql = $"""
            INSERT INTO {table} (table_name, collection_id, scope_signature)
            VALUES (@table, @collection, @signature)
            ON CONFLICT (table_name) DO NOTHING;
            SELECT collection_id, scope_signature FROM {table} WHERE table_name = @table FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, scope.Transaction.Connection, scope.Transaction);
        command.Parameters.AddWithValue("table", requested.Table);
        command.Parameters.AddWithValue("collection", requested.Collection);
        command.Parameters.AddWithValue("signature", requested.Signature);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new ImportSourceScope(requested.Table, reader.GetString(0), reader.GetString(1))
            : requested;
    }

    private static async Task<bool> HoldsRowsAsync(
        ScopeTarget scope, string tableName, CancellationToken cancellationToken)
    {
        var sql = $"SELECT EXISTS (SELECT 1 FROM {SqlIdentifier.QuoteIdentifier(scope.SchemaName)}.{SqlIdentifier.QuoteIdentifier(tableName)})";
        await using var command = new NpgsqlCommand(sql, scope.Transaction.Connection, scope.Transaction);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    // The shared lock holds until the rows commit, so another source cannot take the table over in between.
    private static async Task RequireRecordedSourceAsync(
        NpgsqlTransaction transaction, OgcApiFeaturesSinkTarget target, CancellationToken cancellationToken)
    {
        if (target.SourceKey is null)
        {
            return;
        }

        var sql = $"SELECT scope_signature FROM {ImportSourceScopes.QualifiedTable(target.Schema)} WHERE table_name = @table FOR SHARE";
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("table", target.Table);
        var recorded = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (!string.Equals(OgcApiFeaturesSourceScope.Parse(recorded).SourceKey, target.SourceKey, StringComparison.Ordinal))
        {
            throw new OgcApiFeaturesTargetSourceConflictException(target.Schema, target.Table);
        }
    }
}
