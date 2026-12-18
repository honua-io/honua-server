// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Processes;

internal sealed class ProcessExecuteOnlyRoleStore(string processRunnerRole) : IRoleStore
{
    private static readonly PermissionGrant ExecuteGrant = new()
    {
        Service = "operator:Process",
        Layer = "*",
        Operation = "execute"
    };

    public Task<EffectivePermissions> GetEffectivePermissionsAsync(
        string userId,
        IReadOnlyList<string> roles,
        CancellationToken cancellationToken = default)
    {
        var permissions = roles.Contains(processRunnerRole, StringComparer.OrdinalIgnoreCase)
            ? new[] { ExecuteGrant }
            : Array.Empty<PermissionGrant>();

        return Task.FromResult(new EffectivePermissions
        {
            UserId = userId,
            Roles = roles,
            Permissions = permissions,
            ResolvedAt = DateTimeOffset.UtcNow
        });
    }

    public Task<IReadOnlyList<RoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RoleDefinition>>([]);

    public Task<RoleDefinition?> GetRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
        => Task.FromResult<RoleDefinition?>(null);

    public Task<RoleDefinition> CreateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<RoleDefinition?> UpdateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
        => Task.FromResult<RoleDefinition?>(null);

    public Task<bool> DeleteRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<IReadOnlyList<PermissionGrant>> GetPermissionsAsync(Guid roleId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<PermissionGrant>>([]);

    public Task<IReadOnlyList<PermissionGrant>> SetPermissionsAsync(
        Guid roleId,
        IReadOnlyList<PermissionGrant> permissions,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<PermissionGrant>>([]);
}
