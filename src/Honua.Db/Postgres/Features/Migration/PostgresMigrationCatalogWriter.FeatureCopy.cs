// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

// A copy reads and writes whole tables, so its transactions run under the import statement budget
// instead of the serving timeouts.
internal sealed partial class PostgresMigrationCatalogWriter
{
    public async Task DiscardFeatureCopyAsync(
        string connectionString,
        MigrationFeatureCopyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfUnsafeCopy(request);

        await using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await WasCopiedFromSourceAsync(connection, request, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await IsPublishedAsLayerAsync(transaction, request, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            $"""
            DELETE FROM {_quotedMetadataSchema}.migration_feature_copies
            WHERE target_schema = @targetSchema AND target_table = @targetTable;
            DROP TABLE {TargetIdentifier(request)} RESTRICT;
            """,
            connection,
            transaction);
        AddCopyIdentityParameters(command, request);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    // A publish whose commit outcome was unknown, or a concurrent import, may have put the copy into service. A publish
    // locks its source table before the publish lock, so taking both in that order cannot deadlock with it, and holding
    // them keeps the answer true until the drop.
    private async Task<bool> IsPublishedAsLayerAsync(
        NpgsqlTransaction transaction, MigrationFeatureCopyRequest request, CancellationToken cancellationToken)
    {
        await using (var lockTable = new NpgsqlCommand(
            $"LOCK TABLE {TargetIdentifier(request)} IN ACCESS EXCLUSIVE MODE;", transaction.Connection, transaction))
        {
            await lockTable.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var layersTable = $"{_quotedMetadataSchema}.layers";
        await new LayerPublishLock(layersTable, request.TargetSchema, request.TargetTable)
            .AcquireAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        await using var published = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM {layersTable} WHERE table_schema = @targetSchema AND table_name = @targetTable);",
            transaction.Connection,
            transaction);
        AddCopyIdentityParameters(published, request);
        return await published.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static string TargetIdentifier(MigrationFeatureCopyRequest request)
        => $"\"{request.TargetSchema}\".\"{request.TargetTable}\"";

    // The table, its columns (with geometry type and coordinate system) and its rows are committed together,
    // so a failed copy leaves nothing behind.
    private async Task<long> CopyIntoNewTableAsync(
        NpgsqlConnection connection, MigrationFeatureCopyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ImportStatementBudget.ApplyToStatementsAsync(transaction, cancellationToken).ConfigureAwait(false);

        var target = new FeatureCopyTarget(connection, transaction, TargetIdentifier(request));
        var sourceIdent = $"\"{request.SourceSchema}\".\"{request.SourceTable}\"";
        await using (var create = CopyCommand(
            target,
            $"CREATE TABLE {target.Ident} (LIKE {sourceIdent} INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING IDENTITY INCLUDING INDEXES INCLUDING COMMENTS);"
                + ImportTableOwnership.MarkSql(request.TargetSchema, request.TargetTable)))
        {
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await ReplaceSourceSequenceDefaultsAsync(target, cancellationToken).ConfigureAwait(false);
        await using (var copy = CopyCommand(
            target, $"INSERT INTO {target.Ident} OVERRIDING SYSTEM VALUE SELECT * FROM {sourceIdent};"))
        {
            await copy.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await AdvanceIdentitySequencesPastCopiedRowsAsync(target, cancellationToken).ConfigureAwait(false);
        await RecordCopySourceAsync(target, request, cancellationToken).ConfigureAwait(false);
        var rowCount = await CountRowsAsync(target, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return rowCount;
    }

    private static NpgsqlCommand CopyCommand(FeatureCopyTarget target, string sql)
        => new(sql, target.Connection, target.Transaction) { CommandTimeout = ImportStatementBudget.CommandTimeoutSeconds };

    private static async Task<long> CountRowsAsync(FeatureCopyTarget target, CancellationToken cancellationToken)
    {
        await using var count = CopyCommand(target, $"SELECT COUNT(*) FROM {target.Ident};");
        return (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private void ThrowIfUnsafeCopy(MigrationFeatureCopyRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceSchema);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceTable);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetSchema);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetTable);

        // Defense in depth: never interpolate identifiers that did not pass the
        // safe-identifier guard. Callers should already have validated, but
        // double-check here so the writer never composes hostile SQL.
        if (!IsSafeIdentifier(request.SourceSchema) ||
            !IsSafeIdentifier(request.SourceTable) ||
            !IsSafeIdentifier(request.TargetSchema) ||
            !IsSafeIdentifier(request.TargetTable))
        {
            throw new ArgumentException("Identifiers must be ASCII letter/digit/underscore only.", nameof(request));
        }

        // Neither side of a feature copy may be the metadata schema or a system schema.
        if (ImportTargetSchemaPolicy.IsReserved(request.SourceSchema, _metadataSchemas) ||
            ImportTargetSchemaPolicy.IsReserved(request.TargetSchema, _metadataSchemas))
        {
            throw new ArgumentException(ImportTargetSchemaPolicy.ReservedSchemaMessage, nameof(request));
        }
    }
}
