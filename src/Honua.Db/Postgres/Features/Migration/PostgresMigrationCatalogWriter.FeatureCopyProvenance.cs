// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Db.Postgres.Features.FileImport;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresMigrationCatalogWriter
{
    private async Task<MigrationFeatureCopyOutcome> ReportExistingTargetAsync(
        NpgsqlConnection connection,
        MigrationFeatureCopyRequest request,
        CancellationToken cancellationToken)
    {
        if (!await WasCopiedFromSourceAsync(connection, request, cancellationToken).ConfigureAwait(false))
        {
            Log.FeatureCopyTargetHoldsOtherData(_logger, request.TargetSchema, request.TargetTable);
            return new MigrationFeatureCopyOutcome
            {
                Status = MigrationFeatureCopyStatus.TargetHoldsOtherData,
                RowCount = 0
            };
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ImportStatementBudget.ApplyToStatementsAsync(transaction, cancellationToken).ConfigureAwait(false);
        var existingCount = await CountRowsAsync(
            new FeatureCopyTarget(connection, transaction, TargetIdentifier(request)), cancellationToken).ConfigureAwait(false);
        Log.FeatureCopyAlreadyApplied(_logger, request.TargetSchema, request.TargetTable, existingCount);
        return new MigrationFeatureCopyOutcome
        {
            Status = MigrationFeatureCopyStatus.AlreadyApplied,
            RowCount = existingCount
        };
    }

    private async Task<bool> WasCopiedFromSourceAsync(
        NpgsqlConnection connection,
        MigrationFeatureCopyRequest request,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT 1
            FROM {_quotedMetadataSchema}.migration_feature_copies
            WHERE target_schema = @targetSchema AND target_table = @targetTable
              AND source_schema = @sourceSchema AND source_table = @sourceTable
              AND target_oid = {TargetRelationOidSql};
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        AddCopyIdentityParameters(command, request);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task RecordCopySourceAsync(
        FeatureCopyTarget target,
        MigrationFeatureCopyRequest request,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {_quotedMetadataSchema}.migration_feature_copies (target_schema, target_table, source_schema, source_table, target_oid)
            VALUES (@targetSchema, @targetTable, @sourceSchema, @sourceTable, {TargetRelationOidSql})
            ON CONFLICT (target_schema, target_table) DO UPDATE SET
                source_schema = EXCLUDED.source_schema,
                source_table = EXCLUDED.source_table,
                target_oid = EXCLUDED.target_oid,
                copied_at = NOW();
            """;
        await using var command = new NpgsqlCommand(sql, target.Connection, target.Transaction);
        AddCopyIdentityParameters(command, request);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string TargetRelationOidSql = "to_regclass(format('%I.%I', @targetSchema::text, @targetTable::text))::oid";

    private static void AddCopyIdentityParameters(NpgsqlCommand command, MigrationFeatureCopyRequest request)
    {
        command.Parameters.AddWithValue("@targetSchema", request.TargetSchema);
        command.Parameters.AddWithValue("@targetTable", request.TargetTable);
        command.Parameters.AddWithValue("@sourceSchema", request.SourceSchema);
        command.Parameters.AddWithValue("@sourceTable", request.SourceTable);
    }
}
