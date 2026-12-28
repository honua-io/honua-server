// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader : IFeatureSourceSnapshotFence
{
    public async Task<string> CaptureSnapshotTokenAsync(CancellationToken cancellationToken = default)
    {
        await using var lease = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (_compiledSqlQuery is not null)
        {
            return await CaptureSqlQuerySnapshotTokenAsync(lease, cancellationToken).ConfigureAwait(false);
        }

        var relKind = await ReadRelationKindAsync(lease, cancellationToken).ConfigureAwait(false);
        return relKind is "r" or "p" or "m"
            ? await CaptureHeapSnapshotTokenAsync(lease, cancellationToken).ConfigureAwait(false)
            : await CaptureViewSnapshotTokenAsync(lease, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CaptureSqlQuerySnapshotTokenAsync(
        NpgsqlConnectionLease lease,
        CancellationToken cancellationToken)
    {
        var sql = new SqlBuilder();
        var extentExpr = _geometryColumn is null
            ? "''::text"
            : $"COALESCE(ST_AsText(ST_Extent({_geometryColumn}::geometry)), '')";
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT
                COUNT(*)::bigint,
                COALESCE(MIN({_primaryKeyColumn}::text), ''),
                COALESCE(MAX({_primaryKeyColumn}::text), ''),
                COALESCE(BIT_XOR(hashtextextended({_primaryKeyColumn}::text, 0)), 0)::bigint,
                {extentExpr}
            FROM {BuildSqlQueryFeatureSource(new FeatureQuery(), sql)}
            """);
        await using var command = CreateReadCommand(lease, sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"pg-sqlq:{reader.GetInt64(0)}:{reader.GetString(1)}:{reader.GetString(2)}:{reader.GetInt64(3)}:{reader.GetString(4)}");
    }

    private async Task<string?> ReadRelationKindAsync(NpgsqlConnectionLease lease, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT c.relkind::text FROM pg_catalog.pg_class c WHERE c.oid = pg_catalog.to_regclass($1)",
            lease.Connection,
            lease.Transaction);
        command.Parameters.AddWithValue(_qualifiedTableName);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    // Heap tables expose system columns (tableoid, ctid, xmin) so every insert, update or delete
    // alters the digest without detoasting geometries or wide JSONB attributes.
    private async Task<string> CaptureHeapSnapshotTokenAsync(NpgsqlConnectionLease lease, CancellationToken cancellationToken)
    {
        var whereClause = BuildSnapshotDiscriminatorClause();
        var sql = $"""
            SELECT
                COUNT(*)::bigint,
                COALESCE(MAX(xmin::text::bigint), 0)::bigint,
                COALESCE(SUM(xmin::text::bigint), 0)::text,
                COALESCE(BIT_XOR(hashtextextended(tableoid::text || ':' || ctid::text, 0)), 0)::bigint
            FROM {_qualifiedTableName}
            {whereClause}
            """;
        await using var command = CreateSnapshotCommand(lease, sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"pg-heap:{reader.GetInt64(0)}:{reader.GetInt64(1)}:{reader.GetString(2)}:{reader.GetInt64(3)}");
    }

    private async Task<string> CaptureViewSnapshotTokenAsync(NpgsqlConnectionLease lease, CancellationToken cancellationToken)
    {
        var whereClause = BuildSnapshotDiscriminatorClause();
        var extentExpr = _geometryColumn is null
            ? "''::text"
            : $"COALESCE(ST_AsText(ST_Extent(_honua_snap.{_geometryColumn}::geometry)), '')";
        var sql = $"""
            SELECT
                COUNT(*)::bigint,
                COALESCE(MIN(_honua_snap.{_primaryKeyColumn}::text), ''),
                COALESCE(MAX(_honua_snap.{_primaryKeyColumn}::text), ''),
                COALESCE(BIT_XOR(hashtextextended(_honua_snap::text, 0)), 0)::bigint,
                {extentExpr}
            FROM {_qualifiedTableName} AS _honua_snap
            {whereClause}
            """;
        await using var command = CreateSnapshotCommand(lease, sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"pg-view:{reader.GetInt64(0)}:{reader.GetString(1)}:{reader.GetString(2)}:{reader.GetInt64(3)}:{reader.GetString(4)}");
    }

    private string BuildSnapshotDiscriminatorClause()
        => !string.IsNullOrWhiteSpace(_layerDiscriminatorColumn) && _layerDiscriminatorValue.HasValue
            ? $"WHERE {_layerDiscriminatorColumn} = $1"
            : string.Empty;

    private NpgsqlCommand CreateSnapshotCommand(NpgsqlConnectionLease lease, string sql)
    {
        var command = new NpgsqlCommand(sql, lease.Connection, lease.Transaction);
        if (!string.IsNullOrWhiteSpace(_layerDiscriminatorColumn) && _layerDiscriminatorValue.HasValue)
        {
            command.Parameters.AddWithValue(_layerDiscriminatorValue.Value);
        }

        return command;
    }
}
