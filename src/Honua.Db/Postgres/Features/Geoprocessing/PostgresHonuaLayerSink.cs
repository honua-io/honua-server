// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class PostgresHonuaLayerSink(
    NpgsqlDataSource dataSource,
    IServiceScopeFactory serviceScopeFactory,
    PostgresSchemaConfiguration schemaConfiguration) : IHonuaLayerSink
{
    private const string ReceiptsTableName = "__honua_layer_sink_receipts";

    private readonly NpgsqlDataSource _dataSource = dataSource
        ?? throw new ArgumentNullException(nameof(dataSource));

    private readonly IServiceScopeFactory _serviceScopeFactory = serviceScopeFactory
        ?? throw new ArgumentNullException(nameof(serviceScopeFactory));

    private readonly PostgresSchemaConfiguration _schemaConfiguration = schemaConfiguration
        ?? throw new ArgumentNullException(nameof(schemaConfiguration));

    public async Task<HonuaLayerSinkOutcome> LoadAsync(
        HonuaLayerSinkRequest request,
        IReadOnlyList<HonuaLayerSinkRow> rows,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(rows);

        _ = Identifier(request.Schema, nameof(request.Schema));
        _ = Identifier(request.Table, nameof(request.Table));
        if (request.GeometryColumn is { } geometryColumn)
        {
            _ = Identifier(geometryColumn, nameof(request.GeometryColumn));
        }

        foreach (var key in request.KeyFields)
        {
            _ = Identifier(key, "keyField");
        }

        if (string.IsNullOrWhiteSpace(request.BatchId))
        {
            throw new ArgumentException("BatchId is required for a repeat-safe commit receipt.", nameof(request));
        }

        if (ImportTargetSchemaPolicy.IsReserved(request.Schema, _schemaConfiguration.MetadataSchemas))
        {
            throw new HonuaLayerSinkTargetRefusedException(
                $"schema '{request.Schema}' is reserved for the server and cannot be a pipeline output.");
        }

        try
        {
            return await LoadValidatedAsync(new LayerSinkLoad(request, rows), cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (DescribeRejection(ex) is { } cause)
        {
            throw new HonuaLayerSinkRejectedException(cause, ex);
        }
    }

    // The cause is rebuilt from the error's code and object names: the server's message text can
    // quote stored row values, which the submitter may not be allowed to read.
    private static string? DescribeRejection(PostgresException exception) => exception.SqlState switch
    {
        PostgresErrorCodes.CheckViolation => $"a feature violates check constraint \"{exception.ConstraintName}\"",
        PostgresErrorCodes.NotNullViolation => $"a feature has no value for required column \"{exception.ColumnName}\"",
        PostgresErrorCodes.UniqueViolation
            when !string.Equals(exception.SchemaName, "pg_catalog", StringComparison.Ordinal)
                && !string.Equals(exception.TableName, ReceiptsTableName, StringComparison.Ordinal)
            => $"a feature repeats a value of unique constraint \"{exception.ConstraintName}\"",
        PostgresErrorCodes.ForeignKeyViolation => $"a feature violates foreign key constraint \"{exception.ConstraintName}\"",
        PostgresErrorCodes.UndefinedColumn => "the destination is missing a column the load writes",
        _ when exception.SqlState.StartsWith("22", StringComparison.Ordinal) =>
            "a feature value does not fit its destination column or geometry type",
        _ => null,
    };

    private async Task<HonuaLayerSinkOutcome> LoadValidatedAsync(LayerSinkLoad load, CancellationToken cancellationToken)
    {
        var request = load.Request;
        await using var connection = await OpenCheckedWriterAsync(request, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await EnsureReceiptsTableAsync(connection, transaction, request.Schema, cancellationToken).ConfigureAwait(false);
        await WaitForConflictingLoadsAsync(transaction, request, cancellationToken).ConfigureAwait(false);

        // Resolve ambiguous commit outcomes using the durable receipt rather than blindly
        // repeating an operation whose prior commit status is unknown: a replay of the same
        // (table, batchId) short-circuits here without touching any destination row.
        var existingReceipt = await TryReadReceiptAsync(
            connection, transaction, request.Schema, request.Table, request.BatchId, cancellationToken).ConfigureAwait(false);
        if (existingReceipt is { } replay)
        {
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            return replay;
        }

        var table = await ResolveTableAsync(transaction, load, cancellationToken).ConfigureAwait(false);
        var write = new LayerSinkWrite(transaction, table, load) { Payload = LayerSinkPayload.Build(table, load.Rows) };
        var written = await WriteRowsAsync(write, cancellationToken).ConfigureAwait(false);

        // Inserted — and committed — in the same transaction as the data rows above, so a
        // durable receipt for this batchId exists if and only if the rows were committed.
        await InsertReceiptAsync(
            connection, transaction, request.Schema, request.Table, request.BatchId, request.LoadMode, written, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);

        return new HonuaLayerSinkOutcome(written, request.Schema, request.Table, request.BatchId)
        {
            Warnings = BuildDimensionWarnings(table, load.Rows),
        };
    }

    private static string[] BuildDimensionWarnings(LayerSinkTable table, IReadOnlyList<HonuaLayerSinkRow> rows)
    {
        var forceFunction = table.Columns.Single(column => column.Name == table.GeometryColumn).ForceDimensionFunction;
        if (forceFunction is null)
        {
            return [];
        }

        var hasZ = false;
        var hasM = false;
        foreach (var row in rows)
        {
            if (GeometryColumnDimension.ReadOrdinateMask(row.WellKnownBinary) is not { } mask)
            {
                continue;
            }

            hasZ |= mask.HasZ;
            hasM |= mask.HasM;
            if (hasZ && hasM)
            {
                break;
            }
        }

        return GeometryColumnDimension.DroppedDimensionsWarning(forceFunction, (hasZ, hasM)) is { } warning
            ? [warning]
            : [];
    }

    // A repeat of a batch must see the first one's receipt, whatever its load mode. Replace and upsert also
    // decide what to write from the rows already there, so two of them on one table run in turn.
    private static async Task WaitForConflictingLoadsAsync(
        NpgsqlTransaction transaction, HonuaLayerSinkRequest request, CancellationToken cancellationToken)
    {
        var table = $"honua-layer-sink:{request.Schema}.{request.Table}";
        await LockAsync(transaction, $"{table}:batch:{request.BatchId}", cancellationToken).ConfigureAwait(false);
        if (request.LoadMode != HonuaLayerLoadMode.Append)
        {
            await LockAsync(transaction, $"{table}:reconcile", cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task LockAsync(NpgsqlTransaction transaction, string scope, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@scope, 0))", transaction.Connection, transaction)
        {
            CommandTimeout = 0,
        };
        command.Parameters.AddWithValue("scope", scope);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<NpgsqlConnection> OpenCheckedWriterAsync(HonuaLayerSinkRequest request, CancellationToken cancellationToken)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var serverOwnedTables = scope.ServiceProvider.GetRequiredService<IServerOwnedTableCheck>();
        if (serverOwnedTables is ServerFeatureTable serverFeatureTable)
        {
            // Captured before the writer is rented, so the check on the writer never needs a second lease from this pool.
            await serverFeatureTable.CaptureAsync(cancellationToken).ConfigureAwait(false);
        }

        var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RefuseServerOwnedTargetAsync(new LayerSinkTarget(connection, request), serverOwnedTables, cancellationToken)
                .ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed record LayerSinkTarget(NpgsqlConnection Writer, HonuaLayerSinkRequest Request);

    // Checked on the connection that writes, before any DDL, so it judges the exact database the rows would reach.
    private static async Task RefuseServerOwnedTargetAsync(
        LayerSinkTarget target, IServerOwnedTableCheck serverOwnedTables, CancellationToken cancellationToken)
    {
        var table = new DatabaseTableName(target.Request.Schema, target.Request.Table);
        if (await serverOwnedTables.IsServerOwnedAsync(target.Writer, table, cancellationToken).ConfigureAwait(false))
        {
            throw new HonuaLayerSinkTargetRefusedException(
                $"'{table.Schema}.{table.Table}' is a server-owned table and cannot be a pipeline output.");
        }
    }

    private static async Task<LayerSinkTable> ResolveTableAsync(
        NpgsqlTransaction transaction, LayerSinkLoad load, CancellationToken cancellationToken)
    {
        var request = load.Request;
        if (await LayerSinkTableReader.ReadAsync(transaction, request, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            // Append and keyed upsert may write an authorized published table without
            // adopting it. Only wholesale replacement requires importer ownership.
            if (request.LoadMode == HonuaLayerLoadMode.Replace)
            {
                await ImportTableOwnership.AssertExistingOwnedAsync(
                    transaction.Connection!, request.Schema, request.Table, cancellationToken).ConfigureAwait(false);
                if (load.Rows.Count == 0)
                {
                    throw new HonuaLayerSinkRejectedException(
                        "The input holds no features that can be loaded, so the table's existing rows were kept.");
                }
            }

            return existing;
        }

        if (request.LoadMode == HonuaLayerLoadMode.Append)
        {
            await LockAsync(transaction, $"honua-layer-sink:{request.Schema}.{request.Table}:reconcile", cancellationToken)
                .ConfigureAwait(false);
            if (await LayerSinkTableReader.ReadAsync(transaction, request, cancellationToken).ConfigureAwait(false) is { } createdByPeer)
            {
                return createdByPeer;
            }
        }

        await LayerSinkTableCreation.CreateAsync(transaction, load, cancellationToken).ConfigureAwait(false);
        return await LayerSinkTableReader.ReadAsync(transaction, request, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The new sink destination table was not created.");
    }

    private static async Task EnsureReceiptsTableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        CancellationToken cancellationToken)
    {
        if (await ReceiptsTableExistsAsync(transaction, schema, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await LockAsync(transaction, $"honua-layer-sink:schema:{schema}:receipts", cancellationToken).ConfigureAwait(false);
        if (await ReceiptsTableExistsAsync(transaction, schema, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var sql = $"""
            CREATE SCHEMA IF NOT EXISTS "{schema}";
            CREATE TABLE IF NOT EXISTS "{schema}"."{ReceiptsTableName}" (
                table_name        text NOT NULL,
                batch_id          text NOT NULL,
                load_mode         text NOT NULL,
                features_written  bigint NOT NULL,
                committed_at      timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (table_name, batch_id)
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> ReceiptsTableExistsAsync(
        NpgsqlTransaction transaction, string schema, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {LayerSinkTableReader.TableOidSql} IS NOT NULL", transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", ReceiptsTableName);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task<HonuaLayerSinkOutcome?> TryReadReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string table,
        string batchId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT features_written FROM "{schema}"."{ReceiptsTableName}"
            WHERE table_name = @table AND batch_id = @batchId
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("batchId", batchId);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result is null or DBNull)
        {
            return null;
        }

        return new HonuaLayerSinkOutcome((long)result, schema, table, batchId) { Replayed = true };
    }

    private static async Task InsertReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string table,
        string batchId,
        HonuaLayerLoadMode loadMode,
        long written,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO "{schema}"."{ReceiptsTableName}" (table_name, batch_id, load_mode, features_written)
            VALUES (@table, @batchId, @loadMode, @written)
            ON CONFLICT (table_name, batch_id) DO NOTHING
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("batchId", batchId);
        command.Parameters.AddWithValue("loadMode", loadMode.ToString());
        command.Parameters.AddWithValue("written", written);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task<long> WriteRowsAsync(LayerSinkWrite write, CancellationToken cancellationToken)
        => write.Load.Request.LoadMode switch
        {
            HonuaLayerLoadMode.Replace => ReplaceAsync(write, cancellationToken),
            HonuaLayerLoadMode.Upsert => new LayerSinkUpsert(write).ExecuteAsync(cancellationToken),
            _ => InsertAsync(write, cancellationToken),
        };

    private static async Task<long> ReplaceAsync(LayerSinkWrite write, CancellationToken cancellationToken)
    {
        await using var delete = new NpgsqlCommand(
            $"DELETE FROM {write.Table.QualifiedName}", write.Transaction.Connection, write.Transaction);
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return await InsertAsync(write, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> InsertAsync(LayerSinkWrite write, CancellationToken cancellationToken)
    {
        var sql = LayerSinkRowSql.Insert(write);
        long written = 0;
        foreach (var chunk in write.Chunks())
        {
            await using var command = write.CreateCommand(sql, chunk);
            written += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return written;
    }

    private static string Identifier(string value, string role)
    {
        if (string.IsNullOrWhiteSpace(value) || !IdentifierRegex().IsMatch(value))
        {
            throw new ArgumentException(
                $"{role} identifier is invalid; identifiers must match ^[A-Za-z_][A-Za-z0-9_]*$.",
                nameof(value));
        }

        return value;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*\\z")]
    private static partial Regex IdentifierRegex();
}
