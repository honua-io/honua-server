// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Metadata;

internal sealed class PostgresMetadataV2EnvironmentSnapshotReader : IMetadataV2EnvironmentSnapshotReader
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _snapshotsTable;
    private readonly string _currentTable;

    public string? ManagedFeatureSchema { get; init; }

    public PostgresMetadataV2EnvironmentSnapshotReader(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        _connectionProvider = connectionProvider;
        _snapshotsTable = Infrastructure.SchemaSearchPath.QualifyTable("metadata_v2_snapshots", schemaName);
        _currentTable = Infrastructure.SchemaSearchPath.QualifyTable("metadata_v2_current", schemaName);
    }

    public async ValueTask<MetadataV2GraphSnapshot?> GetCurrentAsync(
        string environment,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return null;
        }

        var sql = $"""
            SELECT s.document, s.etag
            FROM {_currentTable} c
            JOIN {_snapshotsTable} s ON s.environment = c.environment AND s.revision = c.revision
            WHERE c.environment = @environment
            """;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@environment", environment.Trim());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return MaterializeSnapshot(reader.GetString(0), reader.GetString(1));
    }

    public async ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(
        string environment,
        long revision,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return null;
        }

        var sql = $"""
            SELECT document, etag
            FROM {_snapshotsTable}
            WHERE environment = @environment AND revision = @revision
            """;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@environment", environment.Trim());
        command.Parameters.AddWithValue("@revision", revision);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return MaterializeSnapshot(reader.GetString(0), reader.GetString(1));
    }

    public async ValueTask<MetadataV2GraphSnapshot?> GetByEtagAsync(
        string environment,
        string etag,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(environment) || string.IsNullOrWhiteSpace(etag))
        {
            return null;
        }

        var sql = $"""
            SELECT document, etag
            FROM {_snapshotsTable}
            WHERE environment = @environment AND etag = @etag
            ORDER BY revision DESC
            LIMIT 1
            """;
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@environment", environment.Trim());
        command.Parameters.AddWithValue("@etag", etag);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? MaterializeSnapshot(reader.GetString(0), reader.GetString(1))
            : null;
    }

    private MetadataV2GraphSnapshot MaterializeSnapshot(string json, string etag)
    {
        var graph = JsonSerializer.Deserialize(json, MetadataV2JsonContext.Default.MetadataV2Graph)
            ?? throw new InvalidDataException("Metadata v2 graph document was empty.");
        return new MetadataV2GraphSnapshot(MetadataV2EditingConsistency.RepairCanModify(graph), etag, DateTimeOffset.UtcNow)
            .WithManagedFeatureSchema(ManagedFeatureSchema);
    }
}
