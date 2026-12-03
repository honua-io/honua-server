// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Geoprocessing;

internal sealed partial class PostgresHonuaLayerSink(NpgsqlDataSource dataSource) : IHonuaLayerSink
{
    private const char KeyFieldSeparator = '\u001F';
    private const int InsertChunkSize = 5000;
    private const string ReceiptsTableName = "__honua_layer_sink_receipts";

    private readonly NpgsqlDataSource _dataSource = dataSource
        ?? throw new ArgumentNullException(nameof(dataSource));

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

        try
        {
            return await LoadValidatedAsync(new LayerSinkLoad(request, rows), cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (IsDataRejection(ex))
        {
            throw new HonuaLayerSinkRejectedException(ex.MessageText, ex);
        }
    }

    // Data exceptions (class 22), integrity violations (class 23) and an undefined column describe
    // the rejected rows, not the server, so their message is safe to return to the submitter.
    private static bool IsDataRejection(PostgresException exception)
        => exception.SqlState.StartsWith("22", StringComparison.Ordinal)
            || exception.SqlState.StartsWith("23", StringComparison.Ordinal)
            || exception.SqlState == PostgresErrorCodes.UndefinedColumn;

    private async Task<HonuaLayerSinkOutcome> LoadValidatedAsync(LayerSinkLoad load, CancellationToken cancellationToken)
    {
        var request = load.Request;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var table = await ResolveTableAsync(transaction, load, cancellationToken).ConfigureAwait(false);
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
            HonuaLayerLoadMode.Upsert =>
                $"DELETE FROM {write.Table.QualifiedName} WHERE {BuildKeyExpression(write.Table, request.KeyFields)} = ANY(@keys)",
            _ => null,
        };
        if (sql is null)
        {
            return;
        }

        await using var command = new NpgsqlCommand(sql, write.Transaction.Connection, write.Transaction);
        if (request.LoadMode == HonuaLayerLoadMode.Upsert)
        {
            // Compare a deterministic composite of the key fields' text values against the
            // incoming set, so a composite key is matched with a single parameterized ANY(...).
            command.Parameters.Add("keys", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
                BuildIncomingKeys(request.KeyFields, write.Load.Rows).ToArray();
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildKeyExpression(LayerSinkTable table, IReadOnlyList<string> keyFields)
    {
        var builder = new StringBuilder("concat_ws(chr(31)");
        foreach (var field in keyFields)
        {
            builder.Append(", ").Append(KeyAccessor(table, field));
        }

        builder.Append(')');
        return builder.ToString();
    }

    private static string KeyAccessor(LayerSinkTable table, string field)
    {
        if (table.FindField(field) is not null)
        {
            return LayerSinkSql.Quote(field) + "::text";
        }

        return table.AttributesContainer is { } container
            ? $"{LayerSinkSql.Quote(container.Name)}->>{LayerSinkSql.Literal(field)}"
            : throw new HonuaLayerSinkRejectedException($"key field '{field}' has no matching column in the destination.");
    }

    private static HashSet<string> BuildIncomingKeys(
        IReadOnlyList<string> keyFields,
        IReadOnlyList<HonuaLayerSinkRow> rows)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        // Keep each projected document scoped to one iteration while reusing the key builder.
        var builder = new StringBuilder();
        foreach (var document in rows.Select(row => JsonDocument.Parse(row.AttributesJson)))
        {
            using (document)
            {
                var root = document.RootElement;
                builder.Clear();
                for (var i = 0; i < keyFields.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(KeyFieldSeparator);
                    }

                    if (root.TryGetProperty(keyFields[i], out var value) && value.ValueKind != JsonValueKind.Null)
                    {
                        builder.Append(value.ValueKind == JsonValueKind.String
                            ? value.GetString()
                            : value.GetRawText());
                    }
                }

                keys.Add(builder.ToString());
            }
        }

        return keys;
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
        var targets = new List<string> { LayerSinkSql.Quote(table.GeometryColumn) };
        var values = new List<string>
        {
            $"ST_Transform(ST_SetSRID(ST_GeomFromWKB(payload.wkb), payload.srid), {table.Srid.ToString(CultureInfo.InvariantCulture)})",
        };
        foreach (var column in write.Payload.MappedColumns)
        {
            targets.Add(LayerSinkSql.Quote(column.Name));
            values.Add("fields." + LayerSinkSql.Quote(column.Name));
        }

        if (table.AttributesContainer is { } container)
        {
            targets.Add(LayerSinkSql.Quote(container.Name));
            values.Add("payload.attributes");
        }

        if (table.PropertiesMirror is { } mirror)
        {
            targets.Add(LayerSinkSql.Quote(mirror.Name));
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
