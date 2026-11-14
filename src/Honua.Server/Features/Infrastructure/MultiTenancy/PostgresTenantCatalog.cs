// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.ControlPlane;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Infrastructure.MultiTenancy;

internal sealed class PostgresTenantCatalog(JobStoreDatabase database) : ITenantCatalog
{
    private readonly string _table = database.Table("tenant_catalog");

    public Task<TenantRecord?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => database.ExecuteAsync<TenantRecord?>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT body FROM {_table} WHERE tenant_key = @key", connection);
            command.Parameters.AddWithValue("key", OrdinalIgnoreCaseKey.Create(tenantId));
            var body = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            return body is string json ? Read(json) : null;
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken = default)
        => database.ExecuteAsync<IReadOnlyList<TenantRecord>>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"SELECT body FROM {_table}", connection);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var records = new List<TenantRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                records.Add(Read(reader.GetString(0)));
            }
            return records.OrderBy(tenant => tenant.TenantId, StringComparer.OrdinalIgnoreCase).ToArray();
        }, StatementRepeat.SafeToRepeat, cancellationToken);

    public Task<bool> TryAddAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
    {
        var creationId = Guid.NewGuid();
        var body = JsonSerializer.Serialize(tenant, TenantCatalogJsonContext.Default.TenantRecord);
        return database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"""
                INSERT INTO {_table} (tenant_key, creation_id, body) VALUES (@key, @creation, @body)
                ON CONFLICT (tenant_key) DO NOTHING RETURNING creation_id
                """, connection);
            command.Parameters.AddWithValue("key", OrdinalIgnoreCaseKey.Create(tenant.TenantId));
            command.Parameters.AddWithValue("creation", creationId);
            command.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, body);
            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is Guid)
            {
                return true;
            }
            // A retry after an ambiguous commit must retain the original successful result.
            await using var existing = new NpgsqlCommand($"SELECT creation_id FROM {_table} WHERE tenant_key = @key", connection);
            existing.Parameters.AddWithValue("key", OrdinalIgnoreCaseKey.Create(tenant.TenantId));
            return await existing.ExecuteScalarAsync(token).ConfigureAwait(false) is Guid stored && stored == creationId;
        }, StatementRepeat.SafeToRepeat, cancellationToken);
    }

    public Task<TenantRecord?> UpdateAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.Serialize(tenant, TenantCatalogJsonContext.Default.TenantRecord);
        return database.ExecuteAsync<TenantRecord?>(async (connection, _, token) =>
        {
            await using var command = new NpgsqlCommand($"UPDATE {_table} SET body = @body WHERE tenant_key = @key", connection);
            command.Parameters.AddWithValue("key", OrdinalIgnoreCaseKey.Create(tenant.TenantId));
            command.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, body);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 0 ? null : tenant;
        }, StatementRepeat.NotAfterSend, cancellationToken);
    }

    private static TenantRecord Read(string json)
        => JsonSerializer.Deserialize(json, TenantCatalogJsonContext.Default.TenantRecord)
            ?? throw new JsonException("Tenant record is missing.");
}

[JsonSerializable(typeof(TenantRecord))]
internal sealed partial class TenantCatalogJsonContext : JsonSerializerContext;
