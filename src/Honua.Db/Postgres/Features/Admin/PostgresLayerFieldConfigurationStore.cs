// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;
using NpgsqlTypes;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Admin;

internal sealed class PostgresLayerFieldConfigurationStore : ILayerFieldConfigurationStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _fieldsTable;
    private readonly PostgresAdvisorySaveLock _saveLock;

    public PostgresLayerFieldConfigurationStore(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        _connectionProvider = connectionProvider.ThrowIfNull();
        _fieldsTable = Infrastructure.SchemaSearchPath.QualifyTable("layer_fields", schemaName);
        _saveLock = new PostgresAdvisorySaveLock(
            connectionProvider,
            new AdvisorySaveLockScope(PostgresAdvisorySaveLock.LayerFieldSaveScope, schemaName));
    }

    public Task<IAsyncDisposable?> TryLockSaveAsync(int layerId, CancellationToken cancellationToken = default)
        => _saveLock.TryAcquireAsync(layerId.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken);

    public async Task<IReadOnlyList<LayerFieldConfiguration>> GetFieldConfigurationsAsync(
        int layerId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(new LayerFieldRows(transaction, _fieldsTable, layerId), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LayerFieldConfiguration>> UpdateFieldConfigurationsAsync(
        int layerId,
        IReadOnlyList<LayerFieldConfigurationUpdate> updates,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var rows = new LayerFieldRows(transaction, _fieldsTable, layerId);
        await WriteAsync(rows, updates, cancellationToken).ConfigureAwait(false);
        var fields = await ReadAsync(rows, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return fields;
    }

    internal static async Task WriteAsync(
        LayerFieldRows rows,
        IReadOnlyList<LayerFieldConfigurationUpdate> updates,
        CancellationToken cancellationToken)
    {
        const string fieldNameParameter = "fieldName";
        const string aliasParameter = "alias";
        const string domainParameter = "domain";
        const string hiddenParameter = "hidden";

        string sql = $"""
            UPDATE {rows.Table}
            SET
                description = CASE WHEN @keepsAlias THEN description ELSE @{aliasParameter} END,
                domain = CASE WHEN @keepsDomain THEN domain ELSE @{domainParameter} END,
                hidden = COALESCE(@{hiddenParameter}, hidden)
            WHERE layer_id = @layerId
              AND field_name = @{fieldNameParameter}
            """;

        foreach (var update in updates)
        {
            await using var command = new NpgsqlCommand(sql, rows.Transaction.Connection, rows.Transaction);
            command.Parameters.AddWithValue("layerId", rows.LayerId);
            command.Parameters.AddWithValue(fieldNameParameter, update.Name);
            command.Parameters.AddWithValue("keepsAlias", update.KeepsAlias);
            command.Parameters.AddWithValue("keepsDomain", update.KeepsDomain);
            command.Parameters.AddWithValue(aliasParameter, (object?)NormalizeAlias(update.Alias) ?? DBNull.Value);
            var domain = command.Parameters.Add(domainParameter, NpgsqlDbType.Jsonb);
            domain.Value = update.Domain is null
                ? DBNull.Value
                : JsonSerializer.Serialize(update.Domain, MetadataV2JsonContext.Default.MetadataV2FieldDomain);
            var hidden = command.Parameters.Add(hiddenParameter, NpgsqlDbType.Boolean);
            hidden.Value = update.Hidden.HasValue ? update.Hidden.Value : DBNull.Value;

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<IReadOnlyList<LayerFieldConfiguration>> ReadAsync(
        LayerFieldRows rows,
        CancellationToken cancellationToken)
    {
        string sql = $"""
            SELECT field_name, description, domain, hidden
            FROM {rows.Table}
            WHERE layer_id = @layerId
            ORDER BY field_order
            """;

        await using var command = new NpgsqlCommand(sql, rows.Transaction.Connection, rows.Transaction);
        command.Parameters.AddWithValue("layerId", rows.LayerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var fields = new List<LayerFieldConfiguration>();

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string name = reader.GetString(reader.GetOrdinal("field_name"));
            int aliasOrdinal = reader.GetOrdinal("description");
            string? alias = reader.IsDBNull(aliasOrdinal) ? null : reader.GetString(aliasOrdinal);
            int domainOrdinal = reader.GetOrdinal("domain");
            MetadataV2FieldDomain? domain = reader.IsDBNull(domainOrdinal)
                ? null
                : JsonSerializer.Deserialize(
                    reader.GetString(domainOrdinal),
                    MetadataV2JsonContext.Default.MetadataV2FieldDomain);
            bool hidden = reader.GetBoolean(reader.GetOrdinal("hidden"));

            fields.Add(new LayerFieldConfiguration(name, alias, domain, hidden));
        }

        return fields;
    }

    private static string? NormalizeAlias(string? alias)
    {
        var trimmed = alias?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

// The stored field rows of one layer, in the catalog schema's field table.
internal readonly record struct LayerFieldRows(NpgsqlTransaction Transaction, string Table, int LayerId);
