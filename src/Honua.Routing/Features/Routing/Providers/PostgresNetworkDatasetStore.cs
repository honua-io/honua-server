// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Routing.Features.Routing.Providers;

internal sealed class PostgresNetworkDatasetStore : INetworkDatasetStore
{
    private const string SelectColumns =
        "id, name, edge_table, vertex_table, srid, status, topology_version, needs_rebuild, " +
        "description, created_at, updated_at, created_by, updated_by";

    private readonly IDatabaseSessionFactory _sessionFactory;
    private readonly ILogger<PostgresNetworkDatasetStore> _logger;

    public PostgresNetworkDatasetStore(IDatabaseSessionFactory sessionFactory, ILogger<PostgresNetworkDatasetStore> logger)
    {
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<NetworkDatasetRecord>> ListAsync(
        bool includeDisabled = false,
        CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT {SelectColumns}
            FROM honua.network_datasets
            {(includeDisabled ? string.Empty : "WHERE status <> 'disabled'")}
            ORDER BY id;
            """;

        await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);

        var results = new List<NetworkDatasetRecord>();
        await foreach (var record in session.QueryAsync(sql, MapRecord, parameters: null, cancellationToken)
            .ConfigureAwait(false))
        {
            results.Add(record);
        }

        return results;
    }

    public async Task<NetworkDatasetRecord?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var sql = $"""
            SELECT {SelectColumns}
            FROM honua.network_datasets
            WHERE id = @id
            LIMIT 1;
            """;

        await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await session.QuerySingleOrDefaultAsync(
                sql,
                MapRecord,
                new Dictionary<string, object?> { ["id"] = id },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<NetworkDatasetRecord> RegisterAsync(
        NetworkDatasetRecord dataset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataset);

        var saved = await InsertAsync(dataset, cancellationToken).ConfigureAwait(false);
        await EnsureGeographyIndexesAsync(saved).ConfigureAwait(false);
        return saved;
    }

    private async Task<NetworkDatasetRecord> InsertAsync(NetworkDatasetRecord dataset, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO honua.network_datasets
                (id, name, edge_table, vertex_table, srid, status, description, created_by, updated_by)
            VALUES
                (@id, @name, @edge_table, @vertex_table, @srid, @status, @description, @created_by, @updated_by)
            ON CONFLICT (id) DO NOTHING;
            """;

        await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await session.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken)
            .ConfigureAwait(false);
        var affected = await transaction.ExecuteAsync(
                sql,
                new Dictionary<string, object?>
                {
                    ["id"] = dataset.Id,
                    ["name"] = dataset.Name,
                    ["edge_table"] = dataset.EdgeTable,
                    ["vertex_table"] = dataset.VertexTable,
                    ["srid"] = dataset.Srid,
                    ["status"] = dataset.Status,
                    ["description"] = dataset.Description,
                    ["created_by"] = dataset.CreatedBy,
                    ["updated_by"] = dataset.CreatedBy,
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (affected == 0)
        {
            throw new NetworkDatasetAlreadyExistsException(dataset.Id);
        }

        var activeGenerationCount = await transaction.QuerySingleOrDefaultAsync<long>(
                """
                SELECT COUNT(*)::bigint
                FROM honua.network_topology_generations
                WHERE dataset_id = @id AND state = 'active';
                """,
                new Dictionary<string, object?> { ["id"] = dataset.Id },
                cancellationToken)
            .ConfigureAwait(false);
        if (activeGenerationCount != 1)
        {
            throw new InvalidOperationException("Network dataset registration does not have exactly one active topology generation.");
        }

        var saved = await transaction.QuerySingleOrDefaultAsync(
                $"SELECT {SelectColumns} FROM honua.network_datasets WHERE id = @id LIMIT 1;",
                MapRecord,
                new Dictionary<string, object?> { ["id"] = dataset.Id },
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Network dataset registration could not be read back.");

        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return saved;
    }

    public async Task<NetworkDatasetRecord?> UpdateAsync(
        NetworkDatasetRecord dataset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataset);

        if (!await TryUpdateAsync(dataset, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await EnsureGeographyIndexesAsync(dataset).ConfigureAwait(false);
        return await GetAsync(dataset.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryUpdateAsync(NetworkDatasetRecord dataset, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE honua.network_datasets
            SET name = @name,
                edge_table = @edge_table,
                vertex_table = @vertex_table,
                srid = @srid,
                status = @status,
                description = @description,
                updated_by = @updated_by,
                updated_at = now()
            WHERE id = @id;
            """;

        await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var affected = await session.ExecuteAsync(
                sql,
                new Dictionary<string, object?>
                {
                    ["id"] = dataset.Id,
                    ["name"] = dataset.Name,
                    ["edge_table"] = dataset.EdgeTable,
                    ["vertex_table"] = dataset.VertexTable,
                    ["srid"] = dataset.Srid,
                    ["status"] = dataset.Status,
                    ["description"] = dataset.Description,
                    ["updated_by"] = dataset.UpdatedBy,
                },
                cancellationToken)
            .ConfigureAwait(false);

        return affected > 0;
    }

    // The dataset is saved by now and works without the indexes, so neither a failure nor a departed caller fails the request.
    private async Task EnsureGeographyIndexesAsync(NetworkDatasetRecord dataset)
    {
        foreach (var table in new[] { dataset.EdgeTable, dataset.VertexTable })
        {
            try
            {
                await using var session = await _sessionFactory.OpenAsync().ConfigureAwait(false);
                await session.ExecuteAsync(
                        "SELECT honua.ensure_network_geography_index(@network_table);",
                        new Dictionary<string, object?> { ["network_table"] = table })
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is DbException or InvalidOperationException)
            {
                _logger.NetworkGeographyIndexNotCreated(table, dataset.Id, exception);
            }
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        const string sql = "DELETE FROM honua.network_datasets WHERE id = @id;";

        await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var affected = await session.ExecuteAsync(
                sql,
                new Dictionary<string, object?> { ["id"] = id },
                cancellationToken)
            .ConfigureAwait(false);

        return affected > 0;
    }

    private static NetworkDatasetRecord MapRecord(IDatabaseRow row) => new(
        row.GetFieldValue<string>(0),
        row.GetFieldValue<string>(1),
        row.GetFieldValue<string>(2),
        row.GetFieldValue<string>(3),
        row.GetFieldValue<int>(4),
        row.GetFieldValue<string>(5),
        row.GetFieldValue<int>(6),
        row.GetFieldValue<bool>(7),
        row.IsNull(8) ? null : row.GetFieldValue<string>(8),
        row.GetFieldValue<DateTimeOffset>(9),
        row.GetFieldValue<DateTimeOffset>(10),
        row.IsNull(11) ? null : row.GetFieldValue<string>(11),
        row.IsNull(12) ? null : row.GetFieldValue<string>(12));
}
