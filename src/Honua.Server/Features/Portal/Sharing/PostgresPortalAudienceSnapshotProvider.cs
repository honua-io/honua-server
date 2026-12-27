// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Npgsql;

namespace Honua.Server.Features.Portal.Sharing;

internal sealed class PostgresPortalAudienceSnapshotProvider(
    NpgsqlDataSource dataSource, string? schema = null) : IPortalAudienceSnapshotProvider
{
    internal const int DefaultCommandTimeoutSeconds = 15;
    internal const int DefaultMaxServiceIds = 10_000;

    private readonly string _groups = PortalSharingTables.Qualify("portal_community_groups", schema);
    private readonly string _shares = PortalSharingTables.Qualify("portal_item_shares", schema);

    internal int CommandTimeoutSeconds { get; init; } = DefaultCommandTimeoutSeconds;

    internal int MaxServiceIds { get; init; } = DefaultMaxServiceIds;

    internal static string BuildServiceIdsSql(string sharesTable, string groupsTable) => $"""
        SELECT DISTINCT s.item_id
        FROM {sharesTable} AS s
        JOIN {groupsTable} AS g ON g.tenant_key = ANY(@tenants) AND g.group_id = ANY(s.group_ids)
        WHERE s.tenant_key = ANY(@tenants)
          AND (lower(g.owner_name) = lower(@username) OR EXISTS (
            SELECT 1 FROM unnest(g.members) AS m(member)
            WHERE lower(m.member) = lower(@username)))
        ORDER BY s.item_id
        LIMIT @maxServiceIdsPlusOne
        """;

    internal static void EnsureWithinServiceLimit(int count, int maxServiceIds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxServiceIds);
        if (count > maxServiceIds)
        {
            throw new InvalidOperationException(
                $"Portal audience snapshot exceeded the maximum of {maxServiceIds} shared services for this principal.");
        }
    }

    public Task<IReadOnlySet<string>> GetServiceIdsAsync(
        string username, string? tenantId, CancellationToken cancellationToken)
        => GetServiceIdsAsync(username, TenantReadScope.Exact(tenantId), cancellationToken);

    public async Task<IReadOnlySet<string>> GetServiceIdsAsync(
        string username, TenantReadScope scope, CancellationToken cancellationToken)
    {
        var maxServiceIds = MaxServiceIds;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxServiceIds);
        var services = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(BuildServiceIdsSql(_shares, _groups), connection)
        {
            CommandTimeout = CommandTimeoutSeconds
        };
        command.Parameters.AddWithValue("tenants", scope.StorageKeys);
        command.Parameters.AddWithValue("username", username);
        command.Parameters.AddWithValue("maxServiceIdsPlusOne", maxServiceIds + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            services.Add(reader.GetString(0));
        }

        EnsureWithinServiceLimit(services.Count, maxServiceIds);
        return services;
    }
}
