// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Authorization;

internal sealed class PostgresFieldMaskPolicyStore : IFieldMaskPolicyStore, ILayerFieldMaskPolicyLookup, IRegisteredLayerPolicyLookup, IScopedFieldMaskAttributeLookup
{
    private const string PolicyColumns = "policy_id, role, service, layer, attribute, description, created_at, updated_at";
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _table;
    private readonly string _rlsTable;

    public PostgresFieldMaskPolicyStore(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        _connectionProvider = connectionProvider;
        _table = SchemaSearchPath.QualifyTable("rbac_field_mask_policies", schemaName);
        _rlsTable = SchemaSearchPath.QualifyTable("rbac_rls_policies", schemaName);
    }

    internal string Table => _table;

    internal bool HasSameCatalog(IAdoNetDatabaseConnectionProvider provider, string rlsTable)
        => ReferenceEquals(_connectionProvider, provider) && _rlsTable == rlsTable;

    public async Task<IReadOnlyList<FieldMaskPolicy>> ListPoliciesAsync(CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT {PolicyColumns}
            FROM {_table}
            ORDER BY created_at DESC
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        return await ReadPoliciesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FieldMaskPolicy?> GetPolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT {PolicyColumns}
            FROM {_table}
            WHERE policy_id = @policy_id
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("policy_id", NpgsqlDbType.Uuid, policyId);
        var policies = await ReadPoliciesAsync(command, cancellationToken).ConfigureAwait(false);
        return policies.Count == 0 ? null : policies[0];
    }

    public async Task<FieldMaskPolicy> CreatePolicyAsync(FieldMaskPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var sql = $"""
            INSERT INTO {_table}
                (policy_id, role, service, layer, attribute, description, created_at, updated_at)
            VALUES
                (@policy_id, @role, @service, @layer, @attribute, @description, @created_at, @updated_at)
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("policy_id", NpgsqlDbType.Uuid, policy.PolicyId);
        command.Parameters.AddWithValue("role", NpgsqlDbType.Varchar, policy.Role);
        command.Parameters.AddWithValue("service", NpgsqlDbType.Varchar, policy.Service);
        command.Parameters.AddWithValue("layer", NpgsqlDbType.Varchar, policy.Layer);
        command.Parameters.AddWithValue("attribute", NpgsqlDbType.Varchar, policy.Attribute);
        command.Parameters.AddWithValue("description", NpgsqlDbType.Text, (object?)policy.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, policy.CreatedAt);
        command.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, policy.UpdatedAt);

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new DuplicateReadPolicyException(
                $"A field-mask policy for role '{policy.Role}', service '{policy.Service}', layer '{policy.Layer}', attribute '{policy.Attribute}' already exists.",
                ex);
        }

        return policy;
    }

    public async Task<bool> DeletePolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
    {
        var sql = $"DELETE FROM {_table} WHERE policy_id = @policy_id";

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("policy_id", NpgsqlDbType.Uuid, policyId);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return affected > 0;
    }

    public Task<IReadOnlyList<FieldMaskPolicy>> GetEffectivePoliciesAsync(
        IReadOnlyList<string> roles,
        string service,
        string layer,
        CancellationToken cancellationToken = default)
        => PostgresPolicyStoreHelpers.GetEffectivePoliciesAsync(
            new EffectivePolicyQuery<FieldMaskPolicy>
            {
                ConnectionProvider = _connectionProvider,
                Table = _table,
                SelectColumns = PolicyColumns,
                Roles = roles,
                Service = service,
                Layer = layer,
                ReadPoliciesAsync = ReadPoliciesAsync
            },
            cancellationToken);

    public Task<IReadOnlyList<FieldMaskPolicy>> GetPoliciesForLayerAsync(
        IReadOnlyCollection<string> services,
        string layer,
        CancellationToken cancellationToken = default)
        => PostgresPolicyStoreHelpers.GetPoliciesForLayerAsync(
            new LayerPolicyQuery<FieldMaskPolicy>
            {
                ConnectionProvider = _connectionProvider,
                Table = _table,
                SelectColumns = PolicyColumns,
                Services = services,
                Layer = layer,
                ReadPoliciesAsync = ReadPoliciesAsync
            },
            cancellationToken);

    public async Task<RegisteredLayerPolicies?> TryGetRegisteredLayerPoliciesAsync(
        ISecureConnectionRegistry registry,
        RegisteredLayerQuery query,
        CancellationToken cancellationToken)
    {
        var lookup = PostgresRegisteredLayerLookup.TryCreate(
            _connectionProvider, new LayerRegistration(registry, query.ConnectionId));
        if (lookup is null)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var masks = CreateLayerLookup(query);
        var result = await lookup.TryReadAsync<IReadOnlyList<FieldMaskPolicy>>(
            new(masks), ReadPoliciesAsync, cancellationToken).ConfigureAwait(false);
        return result is { } row ? new RegisteredLayerPolicies(row.Value, row.Connection) : null;
    }

    internal NpgsqlBatchCommand CreateLayerLookup(RegisteredLayerQuery query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Layer);
        var services = PostgresPolicyStoreHelpers.NormalizeServiceScopes(query.Services);
        var masks = new NpgsqlBatchCommand(PostgresPolicyStoreHelpers.LayerPolicySql(PolicyColumns, _table, services));
        PostgresPolicyStoreHelpers.BindLayerParameters(masks.Parameters, services, query.Layer);
        return masks;
    }

    public bool CanReadScopedAttributes => System.Transactions.Transaction.Current is null
        && !PostgresMutationTransaction.TryBorrow(_connectionProvider, out _);

    public async Task<IReadOnlyList<ScopedFieldMaskMatch>> GetScopedAttributesAsync(
        FieldMaskScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope.Roles);
        ArgumentNullException.ThrowIfNull(scope.Services);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Layer);
        foreach (var service in scope.Services)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(service);
        }

        // Group byte-identical attribute names only; FieldMaskSource owns trimming, case
        // folding, and fallback ordering when multiple spellings collide.
        var sql = $"""
            SELECT attribute COLLATE pg_catalog."C",
                   bool_or(role = '*' OR LOWER(role) = ANY(@role_names)),
                   bool_or(btrim(role) <> '*' AND LOWER(role) = ANY(@role_names)),
                   bool_or(btrim(role) = '*' OR NOT (btrim(service) = '*' AND btrim(layer) = '*'))
            FROM {_table}
            WHERE (service = '*' OR LOWER(service) IN (SELECT LOWER(s) FROM unnest(@services) AS scopes(s)))
              AND (layer = '*' OR LOWER(layer) = LOWER(@layer))
            GROUP BY attribute COLLATE pg_catalog."C"
            """;
        var roleNames = PostgresPolicyStoreHelpers.NormalizeRoles(scope.Roles).Distinct().ToArray();
        var services = PostgresPolicyStoreHelpers.NormalizeServiceScopes(scope.Services);
        await using var connection = await _connectionProvider.OpenLookupNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("role_names", NpgsqlDbType.Array | NpgsqlDbType.Text, roleNames);
        command.Parameters.AddWithValue("services", NpgsqlDbType.Array | NpgsqlDbType.Text, services);
        command.Parameters.AddWithValue("layer", NpgsqlDbType.Varchar, scope.Layer);
        return await ReadScopedAttributesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ScopedFieldMaskMatch>> ReadScopedAttributesAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = new List<ScopedFieldMaskMatch>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new(reader.GetString(0))
                {
                    MatchesRole = reader.GetBoolean(1),
                    MatchesNamedRole = reader.GetBoolean(2),
                    IsScopedLayerPolicy = reader.GetBoolean(3),
                });
            }

            return result;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];
        }
    }

    private static async Task<IReadOnlyList<FieldMaskPolicy>> ReadPoliciesAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadPoliciesAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<FieldMaskPolicy>> ReadPoliciesAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var policies = new List<FieldMaskPolicy>();
        do
        {
            policies.Add(ReadPolicy(reader));
        }
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));

        return policies;
    }

    internal static FieldMaskPolicy ReadPolicy(NpgsqlDataReader reader)
        => new()
        {
            PolicyId = reader.GetGuid(0),
            Role = reader.GetString(1),
            Service = reader.GetString(2),
            Layer = reader.GetString(3),
            Attribute = reader.GetString(4),
            Description = reader.IsDBNull(5) ? null : reader.GetString(5),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(6),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(7),
        };
}
