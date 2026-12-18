// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Authorization;

internal sealed partial class PostgresRlsPolicyStore
{
    public bool CanResolveWith(IFieldMaskPolicyStore fieldStore)
        => fieldStore is PostgresFieldMaskPolicyStore masks
           && masks.HasSameCatalog(_connectionProvider, _table)
           // A failed legacy-table batch must not abort a caller's transaction.
           && System.Transactions.Transaction.Current is null
           && !PostgresMutationTransaction.TryBorrow(_connectionProvider, out _);

    public async Task<EffectiveReadPolicies> GetEffectiveReadPoliciesAsync(
        IFieldMaskPolicyStore fieldStore,
        IReadOnlyList<string> roles,
        IReadOnlyCollection<string> services,
        string layer,
        CancellationToken cancellationToken = default)
    {
        var query = ValidateCombinedLookup(fieldStore, (roles, services, layer));
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await ReadCombinedAsync(
                (PostgresFieldMaskPolicyStore)fieldStore,
                query,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // The failed batch lease is disposed before these independent reads.
            // A missing table must not drop restrictions from the table that exists.
            return await ReadFallbackPoliciesAsync(fieldStore, query, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct CombinedPolicyQuery(
        IReadOnlyList<string> Roles,
        string[] Scopes,
        string Layer);

    private CombinedPolicyQuery ValidateCombinedLookup(
        IFieldMaskPolicyStore fieldStore,
        (IReadOnlyList<string> Roles, IReadOnlyCollection<string> Services, string Layer) lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup.Roles);
        ArgumentNullException.ThrowIfNull(lookup.Services);
        ArgumentException.ThrowIfNullOrWhiteSpace(lookup.Layer);
        if (!CanResolveWith(fieldStore))
        {
            throw new ArgumentException(
                "The registered policy stores must share their provider and catalog schema.",
                nameof(fieldStore));
        }

        foreach (var service in lookup.Services)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(service);
        }

        return new CombinedPolicyQuery(
            lookup.Roles,
            PostgresPolicyStoreHelpers.NormalizeServiceScopes(lookup.Services),
            lookup.Layer);
    }

    private async Task<EffectiveReadPolicies> ReadFallbackPoliciesAsync(
        IFieldMaskPolicyStore fieldStore,
        CombinedPolicyQuery query,
        CancellationToken cancellationToken)
    {
        var rows = new Dictionary<Guid, RlsPolicy>();
        var fields = new Dictionary<Guid, FieldMaskPolicy>();
        foreach (var service in query.Scopes)
        {
            foreach (var policy in await GetEffectivePoliciesAsync(query.Roles, service, query.Layer, cancellationToken).ConfigureAwait(false))
            {
                rows[policy.PolicyId] = policy;
            }

            foreach (var policy in await fieldStore.GetEffectivePoliciesAsync(query.Roles, service, query.Layer, cancellationToken).ConfigureAwait(false))
            {
                fields[policy.PolicyId] = policy;
            }
        }

        var hasMatchedNamedRowRole = rows.Values.Any(static policy => !IsWildcardRole(policy.Role));
        var hasAnyRowPolicies = rows.Values.Any(static policy => IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer))
            || await HasPoliciesForLayerAsync(query.Scopes, query.Layer, cancellationToken).ConfigureAwait(false);
        var hasScopedNamedRoleRowPolicies = hasMatchedNamedRowRole
            ? rows.Values.Any(static policy => IsScopedNamedRolePolicy(policy.Role, policy.Service, policy.Layer))
            : await HasScopedNamedRolePoliciesForLayerAsync(query.Scopes, query.Layer, cancellationToken).ConfigureAwait(false);
        var hasMatchedNamedFieldRole = fields.Values.Any(static policy => !IsWildcardRole(policy.Role));
        var allLayerFields = hasMatchedNamedFieldRole
            ? fields.Values.ToArray()
            : fieldStore is ILayerFieldMaskPolicyLookup fieldLookup
                ? await fieldLookup.GetPoliciesForLayerAsync(query.Scopes, query.Layer, cancellationToken).ConfigureAwait(false)
                : fields.Values.ToArray();

        return new EffectiveReadPolicies(rows.Values.ToArray(), fields.Values.ToArray())
        {
            HasAnyLayerRowPolicies = hasAnyRowPolicies,
            HasScopedNamedRoleRowPolicies = hasScopedNamedRoleRowPolicies,
            AllLayerFieldPolicies = allLayerFields,
        };
    }

    private async Task<EffectiveReadPolicies> ReadCombinedAsync(
        PostgresFieldMaskPolicyStore masks,
        CombinedPolicyQuery query,
        CancellationToken cancellationToken)
    {
        // Query all policies matching (service, layer) so a single batch supplies both
        // caller-matched policies and layer-level fail-closed state without extra round trips.
        var roleSet = query.Roles.Count == 0
            ? null
            : PostgresPolicyStoreHelpers.NormalizeRoles(query.Roles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var predicate = PostgresPolicyStoreHelpers.LayerPredicate(query.Scopes);
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection.Connection) { EnableErrorBarriers = false };
        batch.BatchCommands.Add(CreatePolicyCommand(
            $"""
            SELECT policy_id, role, service, layer, attribute, claim_type, comparison, description, created_at, updated_at, filter_expression, area_geometry
            FROM {_table}
            WHERE {predicate}
            ORDER BY created_at
            """,
            query));
        batch.BatchCommands.Add(CreatePolicyCommand(
            $"""
            SELECT policy_id, role, service, layer, attribute, description, created_at, updated_at
            FROM {masks.Table}
            WHERE {predicate}
            ORDER BY created_at
            """,
            query));
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rowResult = await ReadRowPoliciesAsync(reader, roleSet, cancellationToken).ConfigureAwait(false);
        if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The field-policy result is missing from the read-policy batch.");
        }

        var (fields, allLayerFields) = await ReadFieldPoliciesAsync(reader, roleSet, cancellationToken).ConfigureAwait(false);
        return new EffectiveReadPolicies(rowResult.Matched, fields)
        {
            HasAnyLayerRowPolicies = rowResult.HasAnyScoped,
            HasScopedNamedRoleRowPolicies = rowResult.HasScopedNamedRole,
            AllLayerFieldPolicies = allLayerFields,
        };
    }

    private readonly record struct RowPolicyBatchResult(
        IReadOnlyList<RlsPolicy> Matched,
        bool HasAnyScoped,
        bool HasScopedNamedRole);

    private static async Task<RowPolicyBatchResult> ReadRowPoliciesAsync(
        NpgsqlDataReader reader,
        HashSet<string>? roleSet,
        CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new RowPolicyBatchResult([], false, false);
        }

        var matched = new List<RlsPolicy>();
        var rowIds = new HashSet<Guid>();
        var hasAnyScoped = false;
        var hasScopedNamedRole = false;
        do
        {
            var policy = new RlsPolicy
            {
                PolicyId = reader.GetGuid(0),
                Role = reader.GetString(1),
                Service = reader.GetString(2),
                Layer = reader.GetString(3),
                Attribute = reader.GetString(4),
                ClaimType = reader.GetString(5),
                Comparison = (RlsComparison)reader.GetInt16(6),
                Description = reader.IsDBNull(7) ? null : reader.GetString(7),
                CreatedAt = reader.GetFieldValue<DateTimeOffset>(8),
                UpdatedAt = reader.GetFieldValue<DateTimeOffset>(9),
                FilterExpression = reader.IsDBNull(10) ? null : reader.GetString(10),
                AreaGeometry = reader.IsDBNull(11) ? null : reader.GetString(11),
            };
            if (IsScopedLayerPolicy(policy.Role, policy.Service, policy.Layer))
            {
                hasAnyScoped = true;
            }

            if (IsScopedNamedRolePolicy(policy.Role, policy.Service, policy.Layer))
            {
                hasScopedNamedRole = true;
            }

            if (IsMatchingRole(policy.Role, roleSet) && rowIds.Add(policy.PolicyId))
            {
                matched.Add(policy);
            }
        }
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));

        return new RowPolicyBatchResult(matched, hasAnyScoped, hasScopedNamedRole);
    }

    private static bool IsWildcardRole(string role)
        => string.Equals(role.Trim(), "*", StringComparison.Ordinal);

    private static bool IsGlobalWildcardScope(string service, string layer)
        => string.Equals(service.Trim(), "*", StringComparison.Ordinal)
           && string.Equals(layer.Trim(), "*", StringComparison.Ordinal);

    private static bool IsScopedLayerPolicy(string role, string service, string layer)
        => IsWildcardRole(role) || !IsGlobalWildcardScope(service, layer);

    private static bool IsScopedNamedRolePolicy(string role, string service, string layer)
        => !IsWildcardRole(role) && !IsGlobalWildcardScope(service, layer);

    private static async Task<(IReadOnlyList<FieldMaskPolicy> Matched, IReadOnlyList<FieldMaskPolicy> All)> ReadFieldPoliciesAsync(
        NpgsqlDataReader reader,
        HashSet<string>? roleSet,
        CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ([], []);
        }

        var matched = new List<FieldMaskPolicy>();
        var all = new List<FieldMaskPolicy>();
        var matchedIds = new HashSet<Guid>();
        var allIds = new HashSet<Guid>();
        do
        {
            var policy = PostgresFieldMaskPolicyStore.ReadPolicy(reader);
            if (allIds.Add(policy.PolicyId))
            {
                all.Add(policy);
            }

            if (IsMatchingRole(policy.Role, roleSet) && matchedIds.Add(policy.PolicyId))
            {
                matched.Add(policy);
            }
        }
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false));

        return (matched, all);
    }

    private static bool IsMatchingRole(string policyRole, HashSet<string>? roleSet)
        => string.Equals(policyRole, "*", StringComparison.Ordinal)
           || roleSet?.Contains(policyRole.Trim()) == true;

    private static NpgsqlBatchCommand CreatePolicyCommand(string sql, CombinedPolicyQuery query)
    {
        var command = new NpgsqlBatchCommand(sql);
        PostgresPolicyStoreHelpers.BindLayerParameters(command.Parameters, query.Scopes, query.Layer);
        return command;
    }
}
