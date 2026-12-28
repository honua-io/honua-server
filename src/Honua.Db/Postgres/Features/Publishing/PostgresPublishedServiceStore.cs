// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Publishing;

internal sealed class PostgresPublishedServiceStore : IPublishedServiceStore
{
    private const string Columns =
        "service_id, intent_id, source_kind, source_id, target_kind, status, document, published_at, updated_at";

    private readonly NpgsqlDataSource _dataSource;
    private readonly string? _configuredSchema;

    public PostgresPublishedServiceStore(
        NpgsqlDataSource dataSource,
        string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
        _ = SchemaSearchPath.ValidateAndQuote(string.IsNullOrWhiteSpace(schemaName) ? "honua" : schemaName);
        _configuredSchema = schemaName;
    }

    public async Task<bool> TryCreateAsync(
        PublishedServiceRecord service,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await PostgresPromotionSchema.ResolveAsync(connection, _configuredSchema, cancellationToken).ConfigureAwait(false);
        var table = SchemaSearchPath.QualifyTable("promotion_published_services", schema);
        var sql = $"""
            INSERT INTO {table} ({Columns})
            VALUES (@service_id, @intent_id, @source_kind, @source_id, @target_kind, @status,
                    @document, @published_at, @updated_at)
            ON CONFLICT (service_id) DO NOTHING
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        AddParameters(command, service);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<PublishedServiceRecord?> GetAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await PostgresPromotionSchema.ResolveAsync(connection, _configuredSchema, cancellationToken).ConfigureAwait(false);
        var table = SchemaSearchPath.QualifyTable("promotion_published_services", schema);
        var sql = $"SELECT document FROM {table} WHERE service_id = @service_id";
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@service_id", NpgsqlDbType.Text, serviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Deserialize(reader.GetString(0))
            : null;
    }

    public async Task<PublishedServiceRecord?> FindByPublicIdAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await PostgresPromotionSchema.ResolveAsync(connection, _configuredSchema, cancellationToken).ConfigureAwait(false);
        var table = SchemaSearchPath.QualifyTable("promotion_published_services", schema);
        var sql = $"SELECT document FROM {table} WHERE lower(service_id) = lower(@service_id) ORDER BY service_id LIMIT 2";
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@service_id", NpgsqlDbType.Text, serviceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var record = Deserialize(reader.GetString(0));
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new PublishedServiceIdentityAmbiguousException(serviceId);
        }

        return record;
    }

    public async Task<IReadOnlyList<string>> FindCollidingPublicIdsAsync(
        IReadOnlyList<string> candidateServiceIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidateServiceIds);
        if (candidateServiceIds.Count == 0)
        {
            return [];
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await PostgresPromotionSchema.ResolveAsync(connection, _configuredSchema, cancellationToken).ConfigureAwait(false);
        var table = SchemaSearchPath.QualifyTable("promotion_published_services", schema);
        var sql = $"""
            SELECT DISTINCT candidate.service_id
            FROM unnest(@candidate_ids) AS candidate(service_id)
            JOIN {table} AS stored ON lower(stored.service_id) = lower(candidate.service_id)
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@candidate_ids", NpgsqlDbType.Array | NpgsqlDbType.Text,
            candidateServiceIds.ToArray());
        var matches = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            matches.Add(reader.GetString(0));
        }

        return matches;
    }

    public async Task SetAsync(
        PublishedServiceRecord service,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await PostgresPromotionSchema.ResolveAsync(connection, _configuredSchema, cancellationToken).ConfigureAwait(false);
        var table = SchemaSearchPath.QualifyTable("promotion_published_services", schema);
        var sql = $"""
            INSERT INTO {table} ({Columns})
            VALUES (@service_id, @intent_id, @source_kind, @source_id, @target_kind, @status,
                    @document, @published_at, @updated_at)
            ON CONFLICT (service_id) DO UPDATE SET
                intent_id = EXCLUDED.intent_id,
                source_kind = EXCLUDED.source_kind,
                source_id = EXCLUDED.source_id,
                target_kind = EXCLUDED.target_kind,
                status = EXCLUDED.status,
                document = EXCLUDED.document,
                published_at = EXCLUDED.published_at,
                updated_at = EXCLUDED.updated_at
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        AddParameters(command, service);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<PublishedServiceRecord>> ListActiveAsync(
        CancellationToken cancellationToken = default)
        => ListAsync(
            "status <> @decommissioned",
            command => command.Parameters.AddWithValue(
                "@decommissioned",
                NpgsqlDbType.Text,
                PublishedServiceStatus.Decommissioned.ToString()),
            cancellationToken);

    public Task<IReadOnlyList<PublishedServiceRecord>> ListBySourceAsync(
        string sourceId,
        CancellationToken cancellationToken = default)
        => ListAsync(
            "source_id = @source_id",
            command => command.Parameters.AddWithValue("@source_id", NpgsqlDbType.Text, sourceId),
            cancellationToken);

    internal const int DefaultMaxPublishedServices = BoundedReadLimits.DefaultMaxRows;

    internal static string BuildListSql(string table, string predicate)
        => $"SELECT document FROM {table} WHERE {predicate} ORDER BY updated_at DESC, service_id LIMIT @max_rows_plus_one";

    private async Task<IReadOnlyList<PublishedServiceRecord>> ListAsync(
        string predicate,
        Action<NpgsqlCommand> addParameters,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schema = await PostgresPromotionSchema.ResolveAsync(connection, _configuredSchema, cancellationToken).ConfigureAwait(false);
        var table = SchemaSearchPath.QualifyTable("promotion_published_services", schema);
        await using var command = new NpgsqlCommand(BuildListSql(table, predicate), connection);
        addParameters(command);
        BoundedReadLimits.Configure(command, DefaultMaxPublishedServices, "@max_rows_plus_one");
        var services = new List<PublishedServiceRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            services.Add(Deserialize(reader.GetString(0)));
        }

        BoundedReadLimits.EnsureWithinLimit(services.Count, DefaultMaxPublishedServices, "Published service list");
        return services;
    }

    private static void AddParameters(NpgsqlCommand command, PublishedServiceRecord service)
    {
        var document = JsonSerializer.Serialize(
            service,
            PublishingJsonContext.Default.PublishedServiceRecord);
        command.Parameters.AddWithValue("@service_id", NpgsqlDbType.Text, service.ServiceId);
        command.Parameters.AddWithValue("@intent_id", NpgsqlDbType.Text, service.IntentId);
        command.Parameters.AddWithValue("@source_kind", NpgsqlDbType.Text, service.SourceKind.ToString());
        command.Parameters.AddWithValue("@source_id", NpgsqlDbType.Text, service.SourceId);
        command.Parameters.AddWithValue("@target_kind", NpgsqlDbType.Text, service.TargetKind.ToString());
        command.Parameters.AddWithValue("@status", NpgsqlDbType.Text, service.Status.ToString());
        command.Parameters.Add(new NpgsqlParameter("@document", NpgsqlDbType.Jsonb) { Value = document });
        command.Parameters.AddWithValue("@published_at", NpgsqlDbType.TimestampTz, service.PublishedAt);
        command.Parameters.AddWithValue("@updated_at", NpgsqlDbType.TimestampTz, service.UpdatedAt);
    }

    private static PublishedServiceRecord Deserialize(string document)
        => JsonSerializer.Deserialize(
               document,
               PublishingJsonContext.Default.PublishedServiceRecord)
           ?? throw new InvalidDataException("Published-service document was empty.");
}
