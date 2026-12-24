// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Authorization;

internal sealed class EffectivePolicyQuery<TPolicy>
{
    public required IAdoNetDatabaseConnectionProvider ConnectionProvider { get; init; }
    public required string Table { get; init; }
    public required string SelectColumns { get; init; }
    public required IReadOnlyList<string> Roles { get; init; }
    public required string Service { get; init; }
    public required string Layer { get; init; }
    public required Func<NpgsqlCommand, CancellationToken, Task<IReadOnlyList<TPolicy>>> ReadPoliciesAsync { get; init; }
}

internal sealed class LayerPolicyQuery<TPolicy>
{
    public required IAdoNetDatabaseConnectionProvider ConnectionProvider { get; init; }
    public required string Table { get; init; }
    public required string SelectColumns { get; init; }
    public required IReadOnlyCollection<string> Services { get; init; }
    public required string Layer { get; init; }
    public required Func<NpgsqlCommand, CancellationToken, Task<IReadOnlyList<TPolicy>>> ReadPoliciesAsync { get; init; }
}

internal sealed record LayerPolicyScope(
    string Table,
    IReadOnlyCollection<string> Services,
    string Layer)
{
    public string RoleScopeFilter { get; init; } = "NOT (service = '*' AND layer = '*' AND role <> '*')";
}

internal static class PostgresPolicyStoreHelpers
{
    public static async Task<IReadOnlyList<TPolicy>> GetEffectivePoliciesAsync<TPolicy>(
        EffectivePolicyQuery<TPolicy> query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Roles);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Service);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Layer);

        await using var connection = await query.ConnectionProvider
            .OpenLookupNpgsqlConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = CreateEffectivePolicyCommand(connection, query);

        try
        {
            return await query.ReadPoliciesAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];
        }
    }

    public static Task<bool> HasPoliciesForLayerAsync(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        LayerPolicyScope scope,
        CancellationToken cancellationToken)
        => HasMatchingLayerPoliciesAsync(connectionProvider, scope, cancellationToken);

    public static Task<bool> HasScopedNamedRolePoliciesForLayerAsync(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        LayerPolicyScope scope,
        CancellationToken cancellationToken)
        => HasMatchingLayerPoliciesAsync(
            connectionProvider,
            scope with { RoleScopeFilter = "role <> '*' AND NOT (service = '*' AND layer = '*')" },
            cancellationToken);

    private static async Task<bool> HasMatchingLayerPoliciesAsync(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        LayerPolicyScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Layer);

        var services = NormalizeServiceScopes(scope.Services);
        var sql = $"""
            SELECT EXISTS (
                SELECT 1
                FROM {scope.Table}
                WHERE {LayerPredicate(services)}
                  AND {scope.RoleScopeFilter}
            )
            """;

        await using var connection = await connectionProvider
            .OpenLookupNpgsqlConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        BindLayerParameters(command.Parameters, services, scope.Layer);

        try
        {
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    public static async Task<IReadOnlyList<TPolicy>> GetPoliciesForLayerAsync<TPolicy>(
        LayerPolicyQuery<TPolicy> query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Layer);

        var services = NormalizeServiceScopes(query.Services);
        var sql = LayerPolicySql(query.SelectColumns, query.Table, services);

        await using var connection = await query.ConnectionProvider
            .OpenLookupNpgsqlConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        BindLayerParameters(command.Parameters, services, query.Layer);

        try
        {
            return await query.ReadPoliciesAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];
        }
    }

    internal static string LayerPolicySql(string selectColumns, string table, string[] services)
        => $"""
            SELECT {selectColumns}
            FROM {table}
            WHERE {LayerPredicate(services)}
            ORDER BY created_at
            """;

    internal static string[] NormalizeServiceScopes(IReadOnlyCollection<string> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.Count switch
        {
            0 => ["*"],
            1 => [services.First()],
            _ => services.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

    internal static IEnumerable<string> NormalizeRoles(IReadOnlyList<string> roles)
        => roles
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name.Trim().ToLowerInvariant());

    private const string LayerMatch = " AND (layer = '*' OR LOWER(layer) = LOWER($2))";
    private const string SingleServiceMatch = "(service = '*' OR LOWER(service) = LOWER($1))" + LayerMatch;

    internal static string LayerPredicate(string[] services)
        => services is [not null]
            ? SingleServiceMatch
            : "(service = '*' OR LOWER(service) IN (SELECT LOWER(s) FROM unnest($1) AS scopes(s)))" + LayerMatch;

    internal static void BindLayerParameters(NpgsqlParameterCollection parameters, string[] services, string layer)
    {
        if (services is [not null])
        {
            parameters.AddWithValue(NpgsqlDbType.Text, services[0]);
        }
        else
        {
            parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, services);
        }

        parameters.AddWithValue(NpgsqlDbType.Varchar, layer);
    }

    private static NpgsqlCommand CreateEffectivePolicyCommand<TPolicy>(
        NpgsqlConnection connection,
        EffectivePolicyQuery<TPolicy> query)
    {
        // Resolve every policy whose scope matches (service, layer) including "*" wildcards
        // and whose role is "*" or one of the principal's roles (case-insensitive).
        var sql = $"""
            SELECT {query.SelectColumns}
            FROM {query.Table}
            WHERE {SingleServiceMatch}
              AND (role = '*' OR LOWER(role) = ANY($3))
            ORDER BY created_at
            """;

        var loweredNames = NormalizeRoles(query.Roles).Distinct().ToArray();

        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(NpgsqlDbType.Varchar, query.Service);
        command.Parameters.AddWithValue(NpgsqlDbType.Varchar, query.Layer);
        command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, loweredNames);
        return command;
    }
}
