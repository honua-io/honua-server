// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class PostgresHonuaLayerSink(
    NpgsqlDataSource dataSource,
    IServiceScopeFactory serviceScopeFactory,
    PostgresSchemaConfiguration schemaConfiguration) : IHonuaLayerSink
{
    private const int InsertChunkSize = 5000;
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
        PostgresErrorCodes.UniqueViolation => $"a feature repeats a value of unique constraint \"{exception.ConstraintName}\"",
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
        await ReconcileExistingRowsAsync(write, cancellationToken).ConfigureAwait(false);
        var written = await InsertAsync(write, cancellationToken).ConfigureAwait(false);

        // Inserted — and committed — in the same transaction as the data rows above, so a
        // durable receipt for this batchId exists if and only if the rows were committed.
        await InsertReceiptAsync(
            connection, transaction, request.Schema, request.Table, request.BatchId, request.LoadMode, written, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);

        return new HonuaLayerSinkOutcome(written, request.Schema, request.Table, request.BatchId);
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
            }

            return existing;
        }

        await LayerSinkTableCreation.CreateAsync(transaction, load, cancellationToken).ConfigureAwait(false);
        return await LayerSinkTableReader.ReadAsync(transaction, request, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The new sink destination table was not created.");
    }

    private sealed record LayerSinkWrite(NpgsqlTransaction Transaction, LayerSinkTable Table, LayerSinkLoad Load)
    {
        public required LayerSinkPayload Payload { get; init; }
    }

    private static async Task EnsureReceiptsTableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        CancellationToken cancellationToken)
    {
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

        return new HonuaLayerSinkOutcome((long)result, schema, table, batchId);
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

    private static async Task ReconcileExistingRowsAsync(LayerSinkWrite write, CancellationToken cancellationToken)
    {
        var request = write.Load.Request;
        var sql = request.LoadMode switch
        {
            HonuaLayerLoadMode.Replace => $"DELETE FROM {write.Table.QualifiedName}",
            HonuaLayerLoadMode.Upsert => BuildKeyedDeleteSql(write.Table, request.KeyFields),
            _ => null,
        };
        if (sql is null)
        {
            return;
        }

        await using var command = new NpgsqlCommand(sql, write.Transaction.Connection, write.Transaction);
        if (request.LoadMode == HonuaLayerLoadMode.Upsert)
        {
            command.Parameters.Add("fieldValues", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value = write.Payload.FieldValues;
            command.Parameters.Add("attributes", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value =
                write.Load.Rows.Select(row => row.AttributesJson).ToArray();
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Incoming key values are cast to the key columns' types the same way the insert casts them,
    // so a key matches by value in its column type rather than by its text, and a null key matches a null key.
    private static string BuildKeyedDeleteSql(LayerSinkTable table, IReadOnlyList<string> keyFields)
    {
        var matches = keyFields.Select(field => KeyMatch(table, field));
        return $"""
            DELETE FROM {table.QualifiedName} AS existing
            USING unnest(@fieldValues, @attributes) AS incoming(field_values, attributes)
            CROSS JOIN LATERAL jsonb_populate_record(NULL::{table.QualifiedName}, incoming.field_values) AS fields
            WHERE {string.Join(" AND ", matches)}
            """;
    }

    private static string KeyMatch(LayerSinkTable table, string field)
    {
        var column = SqlIdentifier.QuoteIdentifier(field);
        if (table.FindField(field) is not null)
        {
            return $"existing.{column} IS NOT DISTINCT FROM fields.{column}";
        }

        return table.AttributesContainer is { } container
            ? $"existing.{SqlIdentifier.QuoteIdentifier(container.Name)}->>{LayerSinkSql.Literal(field)} IS NOT DISTINCT FROM incoming.attributes->>{LayerSinkSql.Literal(field)}"
            : throw new HonuaLayerSinkRejectedException($"key field '{field}' has no matching column in the destination.");
    }

    private static async Task<long> InsertAsync(LayerSinkWrite write, CancellationToken cancellationToken)
    {
        var sql = BuildInsertSql(write);
        var rows = write.Load.Rows;
        long written = 0;
        for (var offset = 0; offset < rows.Count; offset += InsertChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = new Range(offset, Math.Min(offset + InsertChunkSize, rows.Count));
            await using var command = new NpgsqlCommand(sql, write.Transaction.Connection, write.Transaction);
            command.Parameters.Add("wkbs", NpgsqlDbType.Array | NpgsqlDbType.Bytea).Value =
                rows.Take(chunk).Select(row => row.WellKnownBinary).ToArray();
            command.Parameters.Add("srids", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value =
                rows.Take(chunk).Select(row => row.SourceSrid).ToArray();
            command.Parameters.Add("fieldValues", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value =
                write.Payload.FieldValues[chunk];
            command.Parameters.Add("attributes", NpgsqlDbType.Array | NpgsqlDbType.Jsonb).Value =
                rows.Take(chunk).Select(row => row.AttributesJson).ToArray();
            written += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return written;
    }

    // Geometry is transformed from the SRID each feature carries into the destination's SRID;
    // field values are cast to their column types by name.
    private static string BuildInsertSql(LayerSinkWrite write)
    {
        var table = write.Table;
        var targets = new List<string> { SqlIdentifier.QuoteIdentifier(table.GeometryColumn) };
        var values = new List<string>
        {
            $"ST_Transform(ST_SetSRID(ST_GeomFromWKB(payload.wkb), payload.srid), {table.Srid.ToString(CultureInfo.InvariantCulture)})",
        };
        foreach (var column in write.Payload.MappedColumns)
        {
            targets.Add(SqlIdentifier.QuoteIdentifier(column.Name));
            values.Add("fields." + SqlIdentifier.QuoteIdentifier(column.Name));
        }

        if (table.AttributesContainer is { } container)
        {
            targets.Add(SqlIdentifier.QuoteIdentifier(container.Name));
            values.Add("payload.attributes");
        }

        if (table.PropertiesMirror is { } mirror)
        {
            targets.Add(SqlIdentifier.QuoteIdentifier(mirror.Name));
            values.Add($"payload.attributes - {LayerSinkSql.Literal(LayerSinkSql.ReservedBatchField)}");
        }

        return $"""
            INSERT INTO {table.QualifiedName} ({string.Join(", ", targets)})
            SELECT {string.Join(", ", values)}
            FROM unnest(@wkbs, @srids, @fieldValues, @attributes) AS payload(wkb, srid, field_values, attributes)
            CROSS JOIN LATERAL jsonb_populate_record(NULL::{table.QualifiedName}, payload.field_values) AS fields
            """;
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
