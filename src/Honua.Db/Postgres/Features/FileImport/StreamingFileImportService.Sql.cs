// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Migration;
using NetTopologySuite.Features;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private const int TypedColumnBackfillBatchSize = 50_000;
    private const string PromoteImportTypedColumnsSql =
        "SELECT column_name, postgres_type FROM honua.promote_import_typed_columns(@schema_name, @table_name, @columns::jsonb)";
    private const string BackfillImportTypedColumnsSql =
        "SELECT honua.backfill_import_typed_columns(@schema_name, @table_name, @columns::jsonb, @after_id, @batch_size)";
    private const string ImportTableExistsSql = """
        SELECT EXISTS (
            SELECT 1
            FROM pg_catalog.pg_class AS relation
            INNER JOIN pg_catalog.pg_namespace AS namespace
                ON namespace.oid = relation.relnamespace
            WHERE namespace.nspname = @schema_name
              AND relation.relname = @table_name)
        """;

    private static string GetAllowedTableName(string tableName)
    {
        ValidateTableName(tableName);
        return ImportedTableNames.Current(tableName);
    }

    private static async Task<string> ResolvePhysicalTableNameAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken)
    {
        ValidateTableName(tableName);
        var legacyName = ImportedTableNames.Legacy(tableName);
        if (legacyName.Length <= ImportedTableNames.MaxLength)
        {
            return legacyName;
        }

        // Preserve an existing pre-hash table only when its complete physical name
        // fits in PostgreSQL. A longer identifier would have been truncated, and
        // distinct logical names with the same 63-character prefix are then
        // indistinguishable; existence alone cannot prove ownership.
        if (legacyName.Length > ImportedTableNames.MaxIdentifierLength)
        {
            return GetAllowedTableName(tableName);
        }

        await using var command = new NpgsqlCommand(ImportTableExistsSql, connection);
        command.Parameters.AddWithValue("schema_name", schemaName);
        command.Parameters.AddWithValue("table_name", legacyName);
        if ((bool?)await command.ExecuteScalarAsync(cancellationToken) == true)
        {
            return legacyName;
        }

        return GetAllowedTableName(tableName);
    }

    private static async Task<bool> ImportTableExistsAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(ImportTableExistsSql, connection, transaction);
        command.Parameters.AddWithValue("schema_name", schemaName);
        command.Parameters.AddWithValue("table_name", tableName);
        return (bool?)await command.ExecuteScalarAsync(cancellationToken) == true;
    }

    private sealed record TypedColumnPromotion(string Schema, string Table, List<ImportTypedColumn> Columns)
    {
        public ImportAddedColumns.AppendedTable? Appended { get; init; }
    }

    // Columns are added and marked for publishing in one transaction; the backfill after it is resumable.
    private static async Task<IReadOnlyList<ImportTypedColumn>> PromoteTypedColumnsAsync(
        NpgsqlConnection connection, TypedColumnPromotion promotion, CancellationToken cancellationToken)
    {
        List<ImportTypedColumn> promoted;
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await ImportStatementBudget.ApplyToStatementsAsync(transaction, cancellationToken);
            promoted = await AddTypedColumnsAsync(transaction, promotion, cancellationToken);
            await ImportAddedColumns.MarkIfPublishedAsync(transaction, promotion.Appended, cancellationToken);
            await transaction.CommitSafelyAsync(cancellationToken);
        }

        if (promoted.Count > 0)
        {
            await BackfillTypedColumnsAsync(connection, promotion with { Columns = promoted }, cancellationToken);
        }

        return promoted;
    }

    private static async Task<List<ImportTypedColumn>> AddTypedColumnsAsync(
        NpgsqlTransaction transaction, TypedColumnPromotion promotion, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(PromoteImportTypedColumnsSql, transaction.Connection, transaction);
        // A wide table's catalog pass can exceed the client default; the server bound is the import budget.
        command.CommandTimeout = 0;
        command.Parameters.AddWithValue("schema_name", promotion.Schema);
        command.Parameters.AddWithValue("table_name", promotion.Table);
        command.Parameters.Add(new NpgsqlParameter("columns", NpgsqlDbType.Jsonb)
        {
            Value = BuildTypedColumnPayload(promotion.Columns)
        });

        var promoted = new List<ImportTypedColumn>(promotion.Columns.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            promoted.Add(new ImportTypedColumn
            {
                Name = reader.GetString(0),
                PostgresType = reader.GetString(1)
            });
        }

        return promoted;
    }

    // Promotion also returns columns an earlier import already created. Backfill
    // that full set so an upsert that drops a key clears the typed value.
    private static async Task BackfillTypedColumnsAsync(
        NpgsqlConnection connection, TypedColumnPromotion promoted, CancellationToken cancellationToken)
    {
        var payload = BuildTypedColumnPayload(promoted.Columns);
        long afterId = 0;
        while (true)
        {
            // Each batch commits on its own, so the backfill stays resumable under the import budget.
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await ImportStatementBudget.ApplyToStatementsAsync(transaction, cancellationToken);
            await using var command = new NpgsqlCommand(BackfillImportTypedColumnsSql, connection, transaction);
            command.CommandTimeout = 0;
            command.Parameters.AddWithValue("schema_name", promoted.Schema);
            command.Parameters.AddWithValue("table_name", promoted.Table);
            command.Parameters.Add(new NpgsqlParameter("columns", NpgsqlDbType.Jsonb) { Value = payload });
            command.Parameters.AddWithValue("after_id", afterId);
            command.Parameters.AddWithValue("batch_size", TypedColumnBackfillBatchSize);
            var written = await command.ExecuteScalarAsync(cancellationToken);
            await transaction.CommitSafelyAsync(cancellationToken);
            if (written is null or DBNull)
            {
                break;
            }

            var nextId = Convert.ToInt64(written, System.Globalization.CultureInfo.InvariantCulture);
            if (nextId <= afterId)
            {
                break;
            }

            afterId = nextId;
        }
    }

    private static string BuildTypedColumnPayload(List<ImportTypedColumn> columns)
    {
        if (columns.Count == 0)
        {
            return "[]";
        }

        var payload = new StringBuilder(columns.Count * 48);
        payload.Append('[');
        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                payload.Append(',');
            }

            payload.Append("{\"name\":\"");
            payload.Append(columns[i].Name);
            payload.Append("\",\"pgType\":\"");
            payload.Append(columns[i].PostgresType);
            payload.Append("\"}");
        }

        payload.Append(']');
        return payload.ToString();
    }

    private static void ObserveTypedColumns(ImportTypedColumnInference inference, IFeature feature, int sourceRow)
    {
        if (feature.Attributes is null)
        {
            return;
        }

        var names = feature.Attributes.GetNames();
        var values = feature.Attributes.GetValues();
        for (var i = 0; i < names.Length; i++)
        {
            inference.Observe(names[i], values[i], sourceRow);
        }
    }

    private static async Task CreateTableAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        int targetSrid,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CreateImportTableSql, connection);
        command.Parameters.AddWithValue("schema_name", schemaName);
        command.Parameters.AddWithValue("table_name", tableName);
        command.Parameters.AddWithValue("target_srid", targetSrid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureTableAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        int targetSrid,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(EnsureImportTableSql, connection, transaction);
        command.Parameters.AddWithValue("schema_name", schemaName);
        command.Parameters.AddWithValue("table_name", tableName);
        command.Parameters.AddWithValue("target_srid", targetSrid);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string> CreateStagingTableAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        int targetSrid,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(CreateImportStagingTableSql, connection, transaction);
        command.Parameters.AddWithValue("schema_name", schemaName);
        command.Parameters.AddWithValue("table_name", tableName);
        command.Parameters.AddWithValue("target_srid", targetSrid);
        var stagingName = (string?)await command.ExecuteScalarAsync(cancellationToken);
        return stagingName ?? tableName + "__staging";
    }

    private sealed record StagingPromotion(string Schema, string Table, string StagingTable)
    {
        internal required ImportLoadMode LoadMode { get; init; }

        internal required int FeatureCount { get; init; }
        internal ImportCommitParticipant? CommitParticipant { get; init; }
        internal ImportCommitParticipant? ReplacementAdmission { get; init; }
        internal string? PublishingServiceName { get; init; }
        internal required int StorageSrid { get; init; }
        internal double? CoordinateEpoch { get; init; }
        internal ImportedDatasetSpatialMetadata.Identity? ExpectedIdentity { get; init; }
        internal ImportKeyField? KeyField { get; init; }
        internal string? JobId { get; init; }
    }

    private static GeometryFamilyViews.TableScope FamilyViewScope(NpgsqlTransaction transaction, StagingPromotion promotion) => new()
    {
        Connection = transaction.Connection!,
        Transaction = transaction,
        Schema = promotion.Schema,
        Table = promotion.Table
    };

    // Honua's per-type views over the target would block the swap's drop; they are
    // returned so the caller recreates them over the new table.
    private static async Task<IReadOnlyList<GeometryFamilyViews.Detached>> SwapIntoTargetAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        var familyViews = await GeometryFamilyViews.DetachAsync(FamilyViewScope(transaction, promotion), cancellationToken);
        await using var command = new NpgsqlCommand(SwapImportTableSql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema_name", promotion.Schema);
        command.Parameters.AddWithValue("table_name", promotion.Table);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return familyViews;
    }

    // A target created while the source was read loses the same way as the up-front existence check.
    private static async Task ThrowIfCreateOnlyTargetExistsAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        if (promotion.LoadMode.RefusesExistingTarget()
            && await ImportTableExistsAsync(transaction.Connection!, promotion.Schema, promotion.Table, cancellationToken, transaction))
        {
            throw new ImportTargetExistsException();
        }
    }

    private async Task SwapStagingTableAsync(
        NpgsqlConnection connection, StagingPromotion promotion, CancellationToken cancellationToken)
    {
        var (schemaName, tableName, _) = promotion;
        var expectedIdentity = promotion.ExpectedIdentity;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await ImportStatementBudget.ApplyToStatementsAsync(transaction, cancellationToken);
            await ThrowIfCreateOnlyTargetExistsAsync(transaction, promotion, cancellationToken);
            await RequireNotPublishedElsewhereAsync(transaction, promotion, cancellationToken);
            await ValidatePromotionIdentityAsync(
                connection, transaction, schemaName, tableName, expectedIdentity, cancellationToken);
            var previousType = expectedIdentity is null ? null : await ReadImportedGeometryTypeAsync(
                connection, transaction, schemaName, tableName, cancellationToken);
            IReadOnlyList<GeometryFamilyViews.Detached> familyViews = [];
            ImportAddedColumns.AppendedTable? replacedTable = null;
            // Only create-only promotes a uniquely named table; replace keeps the shared swap,
            // including when its target does not exist yet.
            if (promotion.LoadMode == ImportLoadMode.CreateValidated)
            {
                await PromoteFreshStagingTableAsync(transaction, promotion, cancellationToken);
                await RefreshImportedGeometryTypeAsync(connection, schemaName, tableName, cancellationToken, transaction);
            }
            else
            {
                (familyViews, replacedTable) = await ReplaceLiveTableAsync(transaction, (promotion, previousType), cancellationToken);
            }

            await GeometryFamilyViews.AttachAsync(FamilyViewScope(transaction, promotion), familyViews, cancellationToken);
            await ImportAddedColumns.MarkIfPublishedAsync(transaction, replacedTable, cancellationToken);

            var identity = await ImportedDatasetSpatialMetadata.LockAndResolveAsync(
                connection, transaction, schemaName, tableName, "geometry", cancellationToken);
            await ImportedDatasetSpatialMetadata.WriteAsync(
                connection, transaction, _schemaConfiguration.MetadataSchema, schemaName, tableName,
                "geometry", identity, promotion.StorageSrid, promotion.CoordinateEpoch, cancellationToken);
            await RecordKeyFieldAsync(transaction, promotion, cancellationToken);

            if (promotion.JobId is { } jobId)
            {
                await ImportedDatasetSpatialMetadata.RecordCommittingJobAsync(
                    new(transaction, new(_schemaConfiguration.MetadataSchema, schemaName, tableName)), jobId, cancellationToken);
            }

            await InvokeCommitParticipantAsync(promotion.CommitParticipant, CommitScopeOf(transaction, promotion), cancellationToken);

            await transaction.CommitSafelyAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    // The import holds the target lock, so a publish that read the earlier rows has committed by now.
    private Task RequireNotPublishedElsewhereAsync(
        NpgsqlTransaction transaction, StagingPromotion promotion, CancellationToken cancellationToken)
        => PublishedImportLayers.ThrowIfPublishedByAnotherServiceAsync(
            transaction,
            new(new(_schemaConfiguration.MetadataSchema, promotion.Schema, promotion.Table), promotion.PublishingServiceName),
            cancellationToken);

    private static ImportCommitScope CommitScopeOf(NpgsqlTransaction transaction, StagingPromotion promotion) => new()
    {
        Transaction = transaction,
        Schema = promotion.Schema,
        PhysicalTable = promotion.Table,
        FeatureCount = promotion.FeatureCount,
        ReplacesExistingTable = promotion.ExpectedIdentity is not null
    };

    private static ImportCommitScope CommitScopeOf(NpgsqlTransaction transaction, StagedAppend append) => new()
    {
        Transaction = transaction,
        Schema = append.Schema,
        PhysicalTable = append.LiveTable,
        FeatureCount = append.FeatureCount
    };

    private sealed record StagedAppend(string Schema, string LiveTable, string StagingTable)
    {
        internal required int FeatureCount { get; init; }
        internal ImportCommitParticipant? CommitParticipant { get; init; }
        internal required int StorageSrid { get; init; }
        internal double? CoordinateEpoch { get; init; }
        internal ImportedDatasetSpatialMetadata.Identity? ExpectedIdentity { get; init; }
        internal required bool IsNewTarget { get; init; }
        internal ImportKeyField? KeyField { get; init; }
        internal string? AppendOnceId { get; init; }

        internal ImportedDatasetSpatialMetadata.Identity LiveIdentity
            => ExpectedIdentity ?? throw new InvalidDataException("Import target identity is not available for append.");
    }

    private ImportPublishedGeometryGuard.StagedGeometry ReplacementContract(StagingPromotion promotion, string? liveGeometryType)
        => new(new(_schemaConfiguration.MetadataSchema, promotion.Schema, promotion.Table), promotion.StagingTable)
        {
            LiveGeometryType = liveGeometryType,
            ReplacementSrid = promotion.StorageSrid
        };

    private ImportPublishedGeometryGuard.StagedGeometry AppendContract(StagedAppend append, string? liveGeometryType)
        => new(new(_schemaConfiguration.MetadataSchema, append.Schema, append.LiveTable), append.StagingTable)
        {
            LiveGeometryType = liveGeometryType
        };

    private static async Task InsertStagedRowsAsync(
        NpgsqlTransaction transaction, StagedAppend append, CancellationToken cancellationToken)
    {
        var insertSql =
            $"INSERT INTO {SqlIdentifier.QuoteIdentifier(append.Schema)}.{SqlIdentifier.QuoteIdentifier(append.LiveTable)} (geometry, properties) " +
            $"SELECT geometry, properties FROM {SqlIdentifier.QuoteIdentifier(append.Schema)}.{SqlIdentifier.QuoteIdentifier(append.StagingTable)}";
        await using var insert = new NpgsqlCommand(insertSql, transaction.Connection, transaction);
        insert.CommandTimeout = 0;
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string RowsAlreadyAppendedWarning =
        "An earlier attempt of this import had already added these rows, so they were not added again.";

    private async Task<IReadOnlyList<string>> AppendStagingIntoTargetAsync(
        NpgsqlConnection connection, StagedAppend append, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await ImportStatementBudget.ApplyToStatementsAsync(transaction, cancellationToken);
            if (append.IsNewTarget)
            {
                await PromoteNewStagedAppendAsync(transaction, append, cancellationToken);
                await transaction.CommitSafelyAsync(cancellationToken);
                return [];
            }

            await ValidateDirectImportAsync(connection, transaction, append.Schema, append.LiveTable,
                append.StorageSrid, new DirectImportGuard(append.LiveIdentity, append.CoordinateEpoch), cancellationToken);

            var alreadyAppended = append.AppendOnceId is { } appendOnceId
                && await ImportedDatasetSpatialMetadata.JobCommittedAsync(
                    connection, (new(_schemaConfiguration.MetadataSchema, append.Schema, append.LiveTable), appendOnceId), cancellationToken);
            var warnings = alreadyAppended
                ? [RowsAlreadyAppendedWarning]
                : await AppendStagedRowsAsync(transaction, append, cancellationToken);

            await using (var drop = new NpgsqlCommand(DropImportStagingTableSql, connection, transaction))
            {
                drop.Parameters.AddWithValue("schema_name", append.Schema);
                drop.Parameters.AddWithValue("table_name", append.LiveTable);
                await drop.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitSafelyAsync(cancellationToken);
            return warnings;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    // Promotes a brand-new staged append atomically so a process kill during load never leaves an empty live table.
    private async Task PromoteNewStagedAppendAsync(
        NpgsqlTransaction transaction, StagedAppend append, CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        if (await ImportTableExistsAsync(connection, append.Schema, append.LiveTable, cancellationToken, transaction))
        {
            throw new InvalidDataException("Import target identity changed while reading the source.");
        }

        await using (var swap = new NpgsqlCommand(SwapImportTableSql, connection, transaction))
        {
            swap.Parameters.AddWithValue("schema_name", append.Schema);
            swap.Parameters.AddWithValue("table_name", append.LiveTable);
            await swap.ExecuteNonQueryAsync(cancellationToken);
        }

        await RefreshImportedGeometryTypeAsync(connection, append.Schema, append.LiveTable, cancellationToken, transaction);
        var identity = await ImportedDatasetSpatialMetadata.LockAndResolveAsync(
            connection, transaction, append.Schema, append.LiveTable, "geometry", cancellationToken);
        await ImportedDatasetSpatialMetadata.WriteAsync(
            connection, transaction, _schemaConfiguration.MetadataSchema, append.Schema, append.LiveTable, "geometry",
            identity, append.StorageSrid, append.CoordinateEpoch, cancellationToken);
        var promoted = append with { ExpectedIdentity = identity };
        await RecordAppendingJobAsync(transaction, promoted, cancellationToken);
        await RecordNewKeyFieldAsync(transaction, promoted, cancellationToken);
        await InvokeCommitParticipantAsync(promoted.CommitParticipant, CommitScopeOf(transaction, promoted), cancellationToken);
    }

    private async Task<IReadOnlyList<string>> AppendStagedRowsAsync(
        NpgsqlTransaction transaction, StagedAppend append, CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        var (schemaName, liveTableName, stagingTableName) = append;
        if (append.KeyField is { IsStored: true } key)
        {
            await ImportKeyFields.ThrowIfAppendRepeatsKeysAsync(
                new(transaction, schemaName, (liveTableName, stagingTableName)), key, cancellationToken);
        }
        var fitWarnings = await ImportAppendColumnFit.CheckAndWidenAsync(
            transaction, new(schemaName, liveTableName, stagingTableName), cancellationToken);
        var previousType = await ReadImportedGeometryTypeAsync(
            connection, transaction, schemaName, liveTableName, cancellationToken);
        await ImportPublishedGeometryGuard.ThrowIfContractChangesAsync(
            transaction, AppendContract(append, previousType), cancellationToken);
        if (previousType is not null)
        {
            await ClearImportedGeometryTypeAsync(
                connection, transaction, schemaName, liveTableName, cancellationToken);
        }
        await InsertStagedRowsAsync(transaction, append, cancellationToken);

        if (append.IsNewTarget || previousType is not null)
        {
            await RefreshImportedGeometryTypeAsync(
                connection, schemaName, liveTableName, cancellationToken, transaction, previousType);
        }

        await RecordAppendingJobAsync(transaction, append, cancellationToken);
        await RecordNewKeyFieldAsync(transaction, append, cancellationToken);

        await InvokeCommitParticipantAsync(append.CommitParticipant, CommitScopeOf(transaction, append), cancellationToken);
        return fitWarnings;
    }

    // A later attempt finds the rows and must find their key too: an append cannot set one on an existing Dataset.
    private async Task RecordNewKeyFieldAsync(
        NpgsqlTransaction transaction, StagedAppend append, CancellationToken cancellationToken)
    {
        if (append.KeyField is { IsStored: false } key)
        {
            await WriteKeyFieldAsync(
                new(transaction, new(_schemaConfiguration.MetadataSchema, append.Schema, append.LiveTable)), key, cancellationToken);
        }
    }

    private async Task RecordAppendingJobAsync(
        NpgsqlTransaction transaction, StagedAppend append, CancellationToken cancellationToken)
    {
        if (append.AppendOnceId is not { } appendOnceId)
        {
            return;
        }

        var registry = new ImportKeyScope(transaction, new(_schemaConfiguration.MetadataSchema, append.Schema, append.LiveTable));
        if (await ImportedDatasetSpatialMetadata.RecordCommittingJobAsync(registry, appendOnceId, cancellationToken))
        {
            return;
        }

        // A Dataset imported before the registry existed has no row until its first append records one.
        await ImportedDatasetSpatialMetadata.WriteAsync(
            transaction.Connection!, transaction, _schemaConfiguration.MetadataSchema, append.Schema, append.LiveTable, "geometry",
            append.LiveIdentity, append.StorageSrid, append.CoordinateEpoch, cancellationToken);
        await ImportedDatasetSpatialMetadata.RecordCommittingJobAsync(registry, appendOnceId, cancellationToken);
    }

    private static ValueTask InvokeCommitParticipantAsync(
        ImportCommitParticipant? participant, ImportCommitScope scope, CancellationToken cancellationToken)
        => participant is null ? ValueTask.CompletedTask : participant(scope, cancellationToken);

    private static async Task<bool> TargetIsImporterOwnedAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(
            "SELECT obj_description(to_regclass(@relation), 'pg_class')",
            connection, transaction);
        command.Parameters.AddWithValue(
            "relation",
            $"{SqlIdentifier.QuoteIdentifier(schemaName)}.{SqlIdentifier.QuoteIdentifier(tableName)}");
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string marker
            && marker == ImportTableOwnership.Marker;
    }

    private static async Task<bool> HasImporterLayoutAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = @schema_name AND table_name = @table_name
                  AND column_name = 'properties' AND data_type = 'jsonb')
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("schema_name", target.Schema);
        command.Parameters.AddWithValue("table_name", target.Table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task DropStagingTableAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DropImportStagingTableSql, connection);
        command.Parameters.AddWithValue("schema_name", schemaName);
        command.Parameters.AddWithValue("table_name", tableName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Returns the name of the index.
    private static async Task<string> EnsureUpsertKeyAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        IReadOnlyList<string> keyColumns,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(EnsureImportUpsertKeySql, connection, transaction);
        command.Parameters.AddWithValue("schema_name", schemaName);
        command.Parameters.AddWithValue("table_name", tableName);
        command.Parameters.Add("key_columns", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
            .Value = keyColumns.ToArray();
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task AnalyzeTableAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = PostgresSqlSafety.CreateAnalyzeCommand(connection, schemaName, tableName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private string ResolveTargetSchema(string? requestedSchema)
        => _schemaConfiguration.ResolveImportTargetSchema(requestedSchema);

    private Task<NpgsqlConnectionLease> OpenConnectionAsync(CancellationToken cancellationToken)
        => _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken);
}
