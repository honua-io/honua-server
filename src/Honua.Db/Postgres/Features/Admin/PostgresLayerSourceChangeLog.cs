// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed class PostgresLayerSourceChangeLog(IAdoNetDatabaseConnectionProvider connections, string? schemaName = null)
    : ILayerSourceChangeLog
{
    internal const string TableName = "layer_source_changes";

    // A layer whose reads keep failing is written once a minute per server at most, not on every request. A clear
    // on this server forgets the layer at once; another server's clear is noticed when the minute runs out.
    private static readonly TimeSpan _recordedFor = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<(string Table, int LayerId), long> _recentlyRecorded = new();

    private readonly string _table = SchemaSearchPath.QualifyTable(TableName, schemaName);

    public async Task RecordAsync(LayerSourceChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var key = (_table, change.StorageLayerId);
        if (_recentlyRecorded.TryGetValue(key, out var recordedAt)
            && Environment.TickCount64 - recordedAt < (long)_recordedFor.TotalMilliseconds)
        {
            return;
        }

        await InsertAsync(change, cancellationToken).ConfigureAwait(false);
        _recentlyRecorded[key] = Environment.TickCount64;
    }

    public async Task ClearAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"DELETE FROM {_table} WHERE layer_id = @layerId", connection);
        command.Parameters.AddWithValue("layerId", storageLayerId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _recentlyRecorded.TryRemove((_table, storageLayerId), out _);
    }

    public async Task<LayerSourceChange?> FindAsync(int storageLayerId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"SELECT changed_columns, source_missing, detected_at FROM {_table} WHERE layer_id = @layerId",
            connection);
        command.Parameters.AddWithValue("layerId", storageLayerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new LayerSourceChange(storageLayerId, reader.GetFieldValue<string[]>(0))
        {
            SourceMissing = reader.GetBoolean(1),
            DetectedAt = reader.GetFieldValue<DateTimeOffset>(2),
        };
    }

    public async Task<IReadOnlyList<LayerSourceChange>> ListAsync(
        IReadOnlyCollection<int> storageLayerIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storageLayerIds);
        if (storageLayerIds.Count == 0)
        {
            return [];
        }

        var ids = storageLayerIds.ToArray();
        await using var connection = await connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"SELECT layer_id, changed_columns, source_missing, detected_at FROM {_table} WHERE layer_id = ANY(@layerIds)",
            connection);
        command.Parameters.AddWithValue("layerIds", ids);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var changes = new List<LayerSourceChange>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            changes.Add(new LayerSourceChange(reader.GetInt32(0), reader.GetFieldValue<string[]>(1))
            {
                SourceMissing = reader.GetBoolean(2),
                DetectedAt = reader.GetFieldValue<DateTimeOffset>(3),
            });
        }

        return changes;
    }

    // The failing read that records a change still holds its admission slot, so the record is written on a direct
    // connection: waiting for a second slot would stall the read whenever every slot is taken.
    private async Task InsertAsync(LayerSourceChange change, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connections.GetConnectionString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO {_table} (layer_id, changed_columns, source_missing)
            VALUES (@layerId, @columns, @sourceMissing)
            ON CONFLICT (layer_id) DO NOTHING
            """,
            connection);
        command.Parameters.AddWithValue("layerId", change.StorageLayerId);
        command.Parameters.AddWithValue("columns", change.Columns.ToArray());
        command.Parameters.AddWithValue("sourceMissing", change.SourceMissing);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
