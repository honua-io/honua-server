// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Authorization;

internal sealed class PostgresRoleStore : IRoleStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _rolesTable;
    private readonly string _permissionsTable;
    private readonly string _managedUserRolesTable;

    public PostgresRoleStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName = null,
        string? residentSchemaName = null)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        _connectionProvider = connectionProvider;
        var residentSchema = residentSchemaName ?? schemaName;
        _rolesTable = SchemaSearchPath.QualifyTable("rbac_roles", residentSchema);
        _permissionsTable = SchemaSearchPath.QualifyTable("rbac_role_permissions", residentSchema);
        _managedUserRolesTable = SchemaSearchPath.QualifyTable("managed_user_roles", schemaName);
    }

    public async Task<IReadOnlyList<RoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var roles = await ReadRolesAsync(connection, roleId: null, cancellationToken).ConfigureAwait(false);
        return roles;
    }

    public async Task<RoleDefinition?> GetRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var roles = await ReadRolesAsync(connection, roleId, cancellationToken).ConfigureAwait(false);
        return roles.Count == 0 ? null : roles[0];
    }

    public async Task<RoleDefinition> CreateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(role);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var insertRole = $"""
            INSERT INTO {_rolesTable} (role_id, name, description, is_built_in, created_at, updated_at)
            VALUES (@role_id, @name, @description, @is_built_in, @created_at, @updated_at)
            """;

        try
        {
            await using (var command = new NpgsqlCommand(insertRole, connection.Connection, transaction))
            {
                command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, role.RoleId);
                command.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, role.Name);
                command.Parameters.AddWithValue("description", NpgsqlDbType.Text, (object?)role.Description ?? DBNull.Value);
                command.Parameters.AddWithValue("is_built_in", NpgsqlDbType.Boolean, role.IsBuiltIn);
                command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, role.CreatedAt);
                command.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, role.UpdatedAt);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await ReplacePermissionsAsync(connection.Connection, transaction, role.RoleId, role.Permissions, cancellationToken).ConfigureAwait(false);
            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            // Role ids are generated server-side, so a unique violation here is the name.
            throw new RoleNameConflictException(role.Name, ex);
        }

        return role;
    }

    public async Task<RoleDefinition?> UpdateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(role);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Role names and the is_built_in flag are immutable. Membership projections
        // retain role names, so renaming a role would orphan existing assignments.
        var updateRole = $"""
            UPDATE {_rolesTable}
            SET description = @description, updated_at = NOW()
            WHERE role_id = @role_id AND deleted_at IS NULL
            RETURNING name, created_at, is_built_in
            """;

        string storedName;
        DateTimeOffset createdAt;
        bool isBuiltIn;

        await using (var command = new NpgsqlCommand(updateRole, connection.Connection, transaction))
        {
            command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, role.RoleId);
            command.Parameters.AddWithValue("description", NpgsqlDbType.Text, (object?)role.Description ?? DBNull.Value);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }

            storedName = reader.GetString(0);
            createdAt = reader.GetFieldValue<DateTimeOffset>(1);
            isBuiltIn = reader.GetBoolean(2);
        }

        if (!string.Equals(role.Name, storedName, StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Role names cannot be changed after creation.");
        }

        await ReplacePermissionsAsync(connection.Connection, transaction, role.RoleId, role.Permissions, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);

        return new RoleDefinition
        {
            RoleId = role.RoleId,
            Name = storedName,
            Description = role.Description,
            IsBuiltIn = isBuiltIn,
            Permissions = role.Permissions,
            CreatedAt = createdAt,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    public async Task<RoleDefinition?> UpdateRoleDescriptionAsync(
        Guid roleId,
        string? description,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var context = new RoleDescriptionContext
        {
            Connection = connection.Connection,
            Transaction = transaction,
            RoleId = roleId,
            Description = description,
        };
        var updated = await UpdateRoleDescriptionRowAsync(context, cancellationToken).ConfigureAwait(false);
        if (updated is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var permissions = await ReadPermissionsAsync(connection.Connection, transaction, roleId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return new RoleDefinition
        {
            RoleId = updated.RoleId,
            Name = updated.Name,
            Description = updated.Description,
            IsBuiltIn = updated.IsBuiltIn,
            Permissions = permissions,
            CreatedAt = updated.CreatedAt,
            UpdatedAt = updated.UpdatedAt,
        };
    }

    private sealed class RoleDescriptionContext
    {
        public required NpgsqlConnection Connection { get; init; }
        public required NpgsqlTransaction Transaction { get; init; }
        public required Guid RoleId { get; init; }
        public string? Description { get; init; }
    }

    private async Task<RoleDefinition?> UpdateRoleDescriptionRowAsync(
        RoleDescriptionContext context,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {_rolesTable}
            SET description = COALESCE(@description, description), updated_at = NOW()
            WHERE role_id = @role_id AND deleted_at IS NULL
            RETURNING name, description, is_built_in, created_at, updated_at
            """;

        await using var command = new NpgsqlCommand(sql, context.Connection, context.Transaction);
        command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, context.RoleId);
        command.Parameters.AddWithValue("description", NpgsqlDbType.Text, (object?)context.Description ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new RoleDefinition
        {
            RoleId = context.RoleId,
            Name = reader.GetString(0),
            Description = reader.IsDBNull(1) ? null : reader.GetString(1),
            IsBuiltIn = reader.GetBoolean(2),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(3),
            UpdatedAt = reader.GetFieldValue<DateTimeOffset>(4),
        };
    }

    public async Task<bool> DeleteRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Keep the row and globally unique name as a tombstone. Managed-user
        // memberships are name-based, so physically deleting the row would allow a
        // concurrent or later create to inherit stale assignments. Removing grants in
        // the same transaction makes the deleted identity immediately non-authorizing.
        var tombstone = $"""
            UPDATE {_rolesTable}
            SET deleted_at = NOW(), updated_at = NOW()
            WHERE role_id = @role_id
              AND is_built_in = FALSE
              AND deleted_at IS NULL
            RETURNING name
            """;
        string? deletedRoleName;
        await using (var command = new NpgsqlCommand(tombstone, connection.Connection, transaction))
        {
            command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId);
            deletedRoleName = (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (deletedRoleName is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        var deletePermissions = $"DELETE FROM {_permissionsTable} WHERE role_id = @role_id";
        await using (var command = new NpgsqlCommand(deletePermissions, connection.Connection, transaction))
        {
            command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var deleteMemberships = $"DELETE FROM {_managedUserRolesTable} WHERE LOWER(role) = LOWER(@role_name)";
        await using (var command = new NpgsqlCommand(deleteMemberships, connection.Connection, transaction))
        {
            command.Parameters.AddWithValue("role_name", NpgsqlDbType.Varchar, deletedRoleName);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<PermissionGrant>> GetPermissionsAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadPermissionsAsync(connection.Connection, transaction: null, roleId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PermissionGrant>> SetPermissionsAsync(
        Guid roleId,
        IReadOnlyList<PermissionGrant> permissions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(permissions);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // No-op (return empty) when the role does not exist, matching the
        // in-memory store's contract.
        var exists = $"SELECT 1 FROM {_rolesTable} WHERE role_id = @role_id AND deleted_at IS NULL FOR UPDATE";
        await using (var existsCommand = new NpgsqlCommand(exists, connection.Connection, transaction))
        {
            existsCommand.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId);
            var found = await existsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return [];
            }
        }

        await ReplacePermissionsAsync(connection.Connection, transaction, roleId, permissions, cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return permissions;
    }

    public async Task<EffectivePermissions> GetEffectivePermissionsAsync(
        string userId,
        IReadOnlyList<string> roles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roles);

        if (roles.Count == 0)
        {
            return new EffectivePermissions
            {
                UserId = userId ?? string.Empty,
                Roles = roles,
                Permissions = [],
            };
        }

        // Resolve grants across every role whose name matches one of the
        // supplied roles (case-insensitive), de-duplicated. A single set-based
        // query keeps this correct and cheap under concurrent writes.
        var sql = $"""
            SELECT DISTINCT p.service, p.layer, p.operation
            FROM {_rolesTable} r
            JOIN {_permissionsTable} p ON p.role_id = r.role_id
            WHERE LOWER(r.name) = ANY(@role_names)
              AND r.deleted_at IS NULL
            """;

        var loweredNames = roles
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name.Trim().ToLowerInvariant())
            .Distinct()
            .ToArray();

        var grants = new List<PermissionGrant>();

        if (loweredNames.Length > 0)
        {
            await using var connection = await _connectionProvider.OpenLookupNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("role_names", NpgsqlDbType.Array | NpgsqlDbType.Text, loweredNames);

            try
            {
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    grants.Add(new PermissionGrant
                    {
                        Service = reader.GetString(0),
                        Layer = reader.GetString(1),
                        Operation = reader.GetString(2),
                    });
                }
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // Fresh/legacy DB where migration 041 has not created the
                // rbac_roles / rbac_role_permissions tables. Treat as "no grants"
                // so PermissionResolver yields NoMatch and AccessPolicyHelpers
                // falls back to the coarse AccessPolicy instead of 500ing
                // enforced query paths.
                return new EffectivePermissions
                {
                    UserId = userId ?? string.Empty,
                    Roles = roles,
                    Permissions = [],
                };
            }
        }

        return new EffectivePermissions
        {
            UserId = userId ?? string.Empty,
            Roles = roles,
            Permissions = grants,
        };
    }

    private async Task<IReadOnlyList<RoleDefinition>> ReadRolesAsync(
        NpgsqlConnection connection,
        Guid? roleId,
        CancellationToken cancellationToken)
    {
        var filter = roleId.HasValue
            ? "WHERE role_id = @role_id AND deleted_at IS NULL"
            : "WHERE deleted_at IS NULL";
        var sql = $"""
            SELECT role_id, name, description, is_built_in, created_at, updated_at
            FROM {_rolesTable}
            {filter}
            ORDER BY name
            """;

        var roles = new List<RoleDefinition>();
        var permissionsByRole = new Dictionary<Guid, List<PermissionGrant>>();

        try
        {
            await using var command = new NpgsqlCommand(sql, connection);
            if (roleId.HasValue)
            {
                command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId.Value);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetGuid(0);
                permissionsByRole[id] = [];
                roles.Add(new RoleDefinition
                {
                    RoleId = id,
                    Name = reader.GetString(1),
                    Description = reader.IsDBNull(2) ? null : reader.GetString(2),
                    IsBuiltIn = reader.GetBoolean(3),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(4),
                    UpdatedAt = reader.GetFieldValue<DateTimeOffset>(5),
                    Permissions = [],
                });
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // RBAC tables absent (migration 041 not applied): no roles defined.
            return [];
        }

        if (roles.Count == 0)
        {
            return roles;
        }

        var permissionFilter = roleId.HasValue ? "WHERE role_id = @role_id" : string.Empty;
        var permissionSql = $"""
            SELECT role_id, service, layer, operation
            FROM {_permissionsTable}
            {permissionFilter}
            """;

        await using (var permissionCommand = new NpgsqlCommand(permissionSql, connection))
        {
            if (roleId.HasValue)
            {
                permissionCommand.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId.Value);
            }

            await using var reader = await permissionCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetGuid(0);
                if (permissionsByRole.TryGetValue(id, out var list))
                {
                    list.Add(new PermissionGrant
                    {
                        Service = reader.GetString(1),
                        Layer = reader.GetString(2),
                        Operation = reader.GetString(3),
                    });
                }
            }
        }

        return roles
            .Select(role => new RoleDefinition
            {
                RoleId = role.RoleId,
                Name = role.Name,
                Description = role.Description,
                IsBuiltIn = role.IsBuiltIn,
                CreatedAt = role.CreatedAt,
                UpdatedAt = role.UpdatedAt,
                Permissions = permissionsByRole[role.RoleId],
            })
            .ToList();
    }

    private async Task<IReadOnlyList<PermissionGrant>> ReadPermissionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid roleId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT p.service, p.layer, p.operation
            FROM {_permissionsTable} p
            JOIN {_rolesTable} r ON r.role_id = p.role_id
            WHERE p.role_id = @role_id
              AND r.deleted_at IS NULL
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId);

        var grants = new List<PermissionGrant>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                grants.Add(new PermissionGrant
                {
                    Service = reader.GetString(0),
                    Layer = reader.GetString(1),
                    Operation = reader.GetString(2),
                });
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // RBAC tables absent (migration 041 not applied): no grants.
            return [];
        }

        return grants;
    }

    private async Task ReplacePermissionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid roleId,
        IReadOnlyList<PermissionGrant> permissions,
        CancellationToken cancellationToken)
    {
        var delete = $"DELETE FROM {_permissionsTable} WHERE role_id = @role_id";
        await using (var deleteCommand = new NpgsqlCommand(delete, connection, transaction))
        {
            deleteCommand.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId);
            await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (permissions.Count == 0)
        {
            return;
        }

        var insert = $"""
            INSERT INTO {_permissionsTable} (role_id, service, layer, operation)
            VALUES (@role_id, @service, @layer, @operation)
            ON CONFLICT (role_id, service, layer, operation) DO NOTHING
            """;

        foreach (var grant in permissions)
        {
            await using var command = new NpgsqlCommand(insert, connection, transaction);
            command.Parameters.AddWithValue("role_id", NpgsqlDbType.Uuid, roleId);
            command.Parameters.AddWithValue("service", NpgsqlDbType.Varchar, grant.Service);
            command.Parameters.AddWithValue("layer", NpgsqlDbType.Varchar, grant.Layer);
            command.Parameters.AddWithValue("operation", NpgsqlDbType.Varchar, grant.Operation);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
