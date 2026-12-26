// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Thread-safe in-memory <see cref="IRoleStore"/> supporting full CRUD and direct role-to-grant mappings for tests.
/// </summary>
public sealed class InMemoryRoleStore : IRoleStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, RoleDefinition> _roles = [];
    private readonly Dictionary<string, Guid> _roleIdsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _timeProvider;

    public InMemoryRoleStore(
        IEnumerable<RoleDefinition>? seedRoles = null,
        TimeProvider? timeProvider = null,
        bool preserveDeletedNameReservation = true)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        PreserveDeletedNameReservation = preserveDeletedNameReservation;

        if (seedRoles is not null)
        {
            foreach (var role in seedRoles)
            {
                _roles[role.RoleId] = role;
                _roleIdsByName[role.Name] = role.RoleId;
            }
        }
    }

    public bool PreserveDeletedNameReservation { get; }

    public Dictionary<string, IReadOnlyList<PermissionGrant>> GrantsByRole { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<RoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<RoleDefinition> roles = _roles.Values.ToArray();
            return Task.FromResult(roles);
        }
    }

    public Task<RoleDefinition?> GetRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_roles.TryGetValue(roleId, out var role) ? role : null);
        }
    }

    public Task<RoleDefinition> CreateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(role);

        lock (_gate)
        {
            if (_roles.ContainsKey(role.RoleId))
            {
                throw new InvalidOperationException($"Role with ID '{role.RoleId}' already exists.");
            }

            if (_roleIdsByName.ContainsKey(role.Name))
            {
                throw new RoleNameConflictException(role.Name);
            }

            _roles[role.RoleId] = role;
            _roleIdsByName[role.Name] = role.RoleId;
            return Task.FromResult(role);
        }
    }

    public Task<RoleDefinition?> UpdateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(role);

        lock (_gate)
        {
            if (!_roles.TryGetValue(role.RoleId, out var existing))
            {
                return Task.FromResult<RoleDefinition?>(null);
            }

            if (!string.Equals(role.Name, existing.Name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Role names cannot be changed after creation.");
            }

            _roles[role.RoleId] = role;
            return Task.FromResult<RoleDefinition?>(role);
        }
    }

    public Task<RoleDefinition?> UpdateRoleDescriptionAsync(
        Guid roleId,
        string? description,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_roles.TryGetValue(roleId, out var existing))
            {
                return Task.FromResult<RoleDefinition?>(null);
            }

            var updated = new RoleDefinition
            {
                RoleId = existing.RoleId,
                Name = existing.Name,
                Description = description ?? existing.Description,
                IsBuiltIn = existing.IsBuiltIn,
                Permissions = existing.Permissions,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = _timeProvider.GetUtcNow(),
            };

            _roles[roleId] = updated;
            return Task.FromResult<RoleDefinition?>(updated);
        }
    }

    public Task<bool> DeleteRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_roles.TryGetValue(roleId, out var role) || role.IsBuiltIn)
            {
                return Task.FromResult(false);
            }

            if (!_roles.Remove(roleId))
            {
                return Task.FromResult(false);
            }

            if (!PreserveDeletedNameReservation)
            {
                _roleIdsByName.Remove(role.Name);
            }

            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<PermissionGrant>> GetPermissionsAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_roles.TryGetValue(roleId, out var role))
            {
                return Task.FromResult<IReadOnlyList<PermissionGrant>>([]);
            }

            return Task.FromResult(role.Permissions);
        }
    }

    public Task<IReadOnlyList<PermissionGrant>> SetPermissionsAsync(
        Guid roleId,
        IReadOnlyList<PermissionGrant> permissions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(permissions);

        lock (_gate)
        {
            if (!_roles.TryGetValue(roleId, out var existing))
            {
                return Task.FromResult<IReadOnlyList<PermissionGrant>>([]);
            }

            var updated = new RoleDefinition
            {
                RoleId = existing.RoleId,
                Name = existing.Name,
                Description = existing.Description,
                IsBuiltIn = existing.IsBuiltIn,
                Permissions = permissions,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = _timeProvider.GetUtcNow(),
            };

            _roles[roleId] = updated;
            return Task.FromResult(permissions);
        }
    }

    public Task<EffectivePermissions> GetEffectivePermissionsAsync(
        string userId,
        IReadOnlyList<string> roles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roles);

        lock (_gate)
        {
            var grants = new List<PermissionGrant>();
            foreach (var roleName in roles)
            {
                if (GrantsByRole.TryGetValue(roleName, out var directGrants))
                {
                    grants.AddRange(directGrants);
                }

                if (_roleIdsByName.TryGetValue(roleName, out var roleId) && _roles.TryGetValue(roleId, out var role))
                {
                    grants.AddRange(role.Permissions);
                }
            }

            return Task.FromResult(new EffectivePermissions
            {
                UserId = userId,
                Roles = roles,
                Permissions = grants.Distinct().ToArray(),
                ResolvedAt = _timeProvider.GetUtcNow(),
            });
        }
    }
}
