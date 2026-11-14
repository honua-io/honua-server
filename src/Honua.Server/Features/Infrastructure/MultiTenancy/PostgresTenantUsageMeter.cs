// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Npgsql;

namespace Honua.Infrastructure.MultiTenancy;

internal sealed class PostgresTenantUsageMeter(JobStoreDatabase database, NpgsqlDataSource dataSource) : ITenantUsageMeter
{
    private readonly string _table = database.Table("tenant_usage_counts");

    // Preserve the synchronous contract for callers outside the request pipeline without blocking
    // on an async continuation. Request metering and billing export use the asynchronous methods.
    public long RecordRequest(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return 0;
        }
        using var connection = dataSource.OpenConnection();
        using var command = IncrementCommand(connection, tenantId);
        return (long)command.ExecuteScalar()!;
    }

    public async ValueTask<long> RecordRequestAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return 0;
        }
        return await database.ExecuteAsync(async (connection, _, token) =>
        {
            await using var command = IncrementCommand(connection, tenantId);
            return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        }, StatementRepeat.NotAfterSend, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<TenantUsageSnapshot> Snapshot()
    {
        using var connection = dataSource.OpenConnection();
        using var command = SnapshotCommand(connection);
        using var reader = command.ExecuteReader();
        var result = new List<TenantUsageSnapshot>();
        while (reader.Read())
        {
            result.Add(new TenantUsageSnapshot(reader.GetString(0), reader.GetInt64(1)));
        }
        return Ordered(result);
    }

    public async ValueTask<IReadOnlyList<TenantUsageSnapshot>> SnapshotAsync(CancellationToken cancellationToken = default)
        => await database.ExecuteAsync<IReadOnlyList<TenantUsageSnapshot>>(async (connection, _, token) =>
        {
            await using var command = SnapshotCommand(connection);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var result = new List<TenantUsageSnapshot>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                result.Add(new TenantUsageSnapshot(reader.GetString(0), reader.GetInt64(1)));
            }
            return Ordered(result);
        }, StatementRepeat.SafeToRepeat, cancellationToken).ConfigureAwait(false);

    private NpgsqlCommand IncrementCommand(NpgsqlConnection connection, string tenantId)
    {
        var command = new NpgsqlCommand($"""
            INSERT INTO {_table} AS usage (tenant_id, request_count) VALUES (@tenant, 1)
            ON CONFLICT (tenant_id) DO UPDATE SET request_count = usage.request_count + 1
            RETURNING request_count
            """, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        return command;
    }

    private NpgsqlCommand SnapshotCommand(NpgsqlConnection connection)
        => new($"SELECT tenant_id, request_count FROM {_table}", connection);

    private static TenantUsageSnapshot[] Ordered(List<TenantUsageSnapshot> result)
        => result.OrderBy(entry => entry.TenantId, StringComparer.Ordinal).ToArray();
}
