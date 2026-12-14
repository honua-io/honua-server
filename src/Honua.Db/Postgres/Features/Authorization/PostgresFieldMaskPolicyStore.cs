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

internal sealed class PostgresFieldMaskPolicyStore : IFieldMaskPolicyStore, ILayerFieldMaskPolicyLookup, IRegisteredLayerPolicyLookup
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
            throw new InvalidOperationException(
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
        if (!CanBatchRegistration(registry, query))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Layer);
        var services = PostgresPolicyStoreHelpers.NormalizeServiceScopes(query.Services);
        var masks = new NpgsqlBatchCommand(PostgresPolicyStoreHelpers.LayerPolicySql(PolicyColumns, _table, services));
        PostgresPolicyStoreHelpers.BindLayerParameters(masks.Parameters, services, query.Layer);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection.Connection) { EnableErrorBarriers = false };
        batch.BatchCommands.Add(masks);
        batch.BatchCommands.Add(PostgresSecureConnectionRegistry.CreateLookupBatchCommand(query.ConnectionId));
        try
        {
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var policies = await ReadPoliciesAsync(reader, cancellationToken).ConfigureAwait(false);
            if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The connection result is missing from the registered layer batch.");
            }

            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? TryReadRegistration(reader, policies)
                : new RegisteredLayerPolicies(policies, null);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable
            or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.InsufficientPrivilege)
        {
            // Legacy catalogs and restricted roles need the standalone reads in policy-first order.
            return null;
        }
    }

    private bool CanBatchRegistration(ISecureConnectionRegistry registry, RegisteredLayerQuery query)
        => registry is PostgresSecureConnectionRegistry postgres
            && postgres.SharesPrimaryProvider(_connectionProvider)
            && !string.IsNullOrWhiteSpace(query.ConnectionId)
            && System.Transactions.Transaction.Current is null
            && !PostgresMutationTransaction.TryBorrow(_connectionProvider, out _);

    private static RegisteredLayerPolicies? TryReadRegistration(
        NpgsqlDataReader reader, IReadOnlyList<FieldMaskPolicy> policies)
    {
        try
        {
            return new RegisteredLayerPolicies(policies, PostgresSecureConnectionRegistry.ReadDataConnection(reader));
        }
        catch (Exception ex) when (ex is InvalidCastException or ArgumentException or InvalidOperationException or OverflowException)
        {
            // A malformed registration must not supersede a denial from the schema policy.
            return null;
        }
    }

    private static async Task<IReadOnlyList<FieldMaskPolicy>> ReadPoliciesAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadPoliciesAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<FieldMaskPolicy>> ReadPoliciesAsync(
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
