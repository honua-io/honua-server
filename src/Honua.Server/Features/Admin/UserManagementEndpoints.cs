// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class UserManagementEndpoints
{
    // The user-list page size is capped so an admin request cannot take an unbounded page.
    private const int MaxListLimit = 1_000;

    private const int MaxRoleNameLength = 256;

    internal sealed class UserManagementEndpointsLog;

    internal static partial class UserManagementLog
    {
        [LoggerMessage(EventId = 4520, Level = LogLevel.Information,
            Message = "Listed {Count} users (total: {TotalCount})")]
        public static partial void UsersListed(ILogger logger, int count, int totalCount);

        [LoggerMessage(EventId = 4521, Level = LogLevel.Information,
            Message = "Updated roles for user '{UserId}': {RoleCount} roles assigned")]
        public static partial void UserRolesUpdated(ILogger logger, string userId, int roleCount);

        [LoggerMessage(EventId = 4522, Level = LogLevel.Information,
            Message = "Deprovisioned user '{UserId}'")]
        public static partial void UserDeprovisioned(ILogger logger, string userId);

        [LoggerMessage(EventId = 4523, Level = LogLevel.Information,
            Message = "Resolved effective permissions for user '{UserId}': {PermissionCount} permissions")]
        public static partial void EffectivePermissionsResolved(ILogger logger, string userId, int permissionCount);
    }

    public static void MapUserManagementEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/users")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Users")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        var list = AdminHttpOperationRouteBinding.ForAccess("admin.user.list", "/users");
        group.MapMethods(list.RoutePattern, list.Methods, HandleListUsers)
            .WithAdminOperation(list.Definition).WithDisplayName("List Users");

        var get = AdminHttpOperationRouteBinding.ForAccess("admin.user.get", "/users");
        group.MapMethods(get.RoutePattern, get.Methods, HandleGetUser)
            .WithAdminOperation(get.Definition).WithDisplayName("Get User");

        // Granting roles or removing identities changes identity authority, so general admin
        // write is not enough.
        var updateRoles = AdminHttpOperationRouteBinding.ForAccess("admin.user.roles.update", "/users");
        group.MapMethods(updateRoles.RoutePattern, updateRoles.Methods, HandleUpdateUserRoles)
            .WithAdminOperation(updateRoles.Definition).WithDisplayName("Update User Roles")
            .RequireAdminCredentialManagementAuthorization();

        var delete = AdminHttpOperationRouteBinding.ForAccess("admin.user.deprovision", "/users");
        group.MapMethods(delete.RoutePattern, delete.Methods, HandleDeleteUser)
            .WithAdminOperation(delete.Definition).WithDisplayName("Deprovision User")
            .RequireAdminCredentialManagementAuthorization();

        var effective = AdminHttpOperationRouteBinding.ForAccess("admin.user.effective-permissions", "/users");
        group.MapMethods(effective.RoutePattern, effective.Methods, HandleGetEffectivePermissions)
            .WithAdminOperation(effective.Definition).WithDisplayName("Get User Effective Permissions");

        group.MapPost(string.Empty, HandleCreateLocalUser)
            .WithDisplayName("Create Local User")
            .RequireAdminCredentialManagementAuthorization();

        group.MapPut("/{id}/password", HandleResetUserPassword)
            .WithDisplayName("Reset Local User Password")
            .RequireAdminCredentialManagementAuthorization();
    }

    private static UserResponse ToResponse(ManagedUser u) => new()
    {
        UserId = u.UserId,
        DisplayName = u.DisplayName,
        Email = u.Email,
        ProvisioningSource = u.ProvisioningSource,
        ProviderId = u.ProviderId,
        IsActive = u.IsActive,
        Roles = u.Roles,
        CreatedAt = u.CreatedAt,
        UpdatedAt = u.UpdatedAt,
    };

    private static async Task<IResult> HandleCreateLocalUser(
        CreateLocalUserRequest request,
        [FromServices] ILocalUserStore localUserStore,
        [FromServices] ILogger<UserManagementEndpointsLog> logger,
        HttpContext context)
    {
        var username = request.Username?.Trim() ?? string.Empty;
        if (username.Length is < 1 or > 128)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Username must be between 1 and 128 characters."));
        }

        if (username.Equals("admin", StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.Conflict(ApiResponse<object>.Failure("Username 'admin' is reserved for the built-in administrator."));
        }

        if (string.IsNullOrEmpty(request.Password) || request.Password.Length < 8 || request.Password.Length > 1024)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Password must be between 8 and 1024 characters."));
        }

        var roles = request.Roles is { Count: > 0 } requestedRoles
            ? requestedRoles.Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : ["viewer"];
        if (roles.Any(static r => r.Length > MaxRoleNameLength))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure($"Role names must be at most {MaxRoleNameLength} characters."));
        }

        try
        {
            var passwordHash = LocalUserPasswordHasher.Hash(request.Password);
            var created = await localUserStore.CreateLocalUserAsync(
                new CreateLocalUserInput(
                    Username: username,
                    DisplayName: string.IsNullOrWhiteSpace(request.DisplayName) ? username : request.DisplayName.Trim(),
                    Email: string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim(),
                    PasswordHash: passwordHash,
                    Roles: roles),
                context.RequestAborted).ConfigureAwait(false);
            if (created is null)
            {
                return TypedResults.Conflict(ApiResponse<object>.Failure($"User '{username}' already exists."));
            }

            return TypedResults.Created(
                $"/api/v1/admin/users/{Uri.EscapeDataString(created.UserId)}",
                ApiResponse<UserResponse>.CreateSuccess(ToResponse(created)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            UserManagementLog.GetUserFailed(logger, username, ex);
            return TypedResults.Problem(
                title: "User creation failed",
                detail: "An internal error occurred while creating the user.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> HandleResetUserPassword(
        string id,
        ResetUserPasswordRequest request,
        [FromServices] IUserStore userStore,
        [FromServices] ILocalUserStore localUserStore,
        [FromServices] ILogger<UserManagementEndpointsLog> logger,
        HttpContext context)
    {
        if (string.IsNullOrEmpty(request.Password) || request.Password.Length < 8 || request.Password.Length > 1024)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Password must be between 8 and 1024 characters."));
        }

        try
        {
            var existing = await userStore.GetUserAsync(id, context.RequestAborted).ConfigureAwait(false);
            if (existing is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("User not found"));
            }

            if (!existing.IsActive)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure("Cannot reset password for an inactive user."));
            }

            var passwordHash = LocalUserPasswordHasher.Hash(request.Password);
            var updated = await localUserStore.UpdateLocalUserPasswordHashAsync(
                existing.UserId,
                passwordHash,
                context.RequestAborted).ConfigureAwait(false);
            if (updated is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("User not found"));
            }

            return TypedResults.Ok(ApiResponse<UserResponse>.CreateSuccess(ToResponse(updated)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            UserManagementLog.GetUserFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Password reset failed",
                detail: "An internal error occurred while resetting the user's password.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<UserListResponse>>, ProblemHttpResult>>
        HandleListUsers(
            [FromServices] IUserStore store,
            [FromServices] ILogger<UserManagementEndpointsLog> logger,
            HttpContext context,
            [FromQuery] string? source = null,
            [FromQuery] string? role = null,
            [FromQuery] bool? active = null,
            [FromQuery] int limit = 100,
            [FromQuery] int offset = 0)
    {
        try
        {
            var filter = new UserListFilter
            {
                ProvisioningSource = source,
                Role = role,
                IsActive = active,
                Limit = Math.Min(limit, MaxListLimit),
                Offset = offset,
            };

            var result = await store.ListUsersAsync(filter, context.RequestAborted);
            var response = new UserListResponse
            {
                Users = result.Users.Select(ToResponse).ToList(),
                TotalCount = result.TotalCount,
            };

            UserManagementLog.UsersListed(logger, response.Users.Count, response.TotalCount);
            return TypedResults.Ok(ApiResponse<UserListResponse>.CreateSuccess(response));
        }
        // Intentional catch-all request-handling boundary: this is the user
        // listing endpoint; the failure is logged and mapped to a generic error
        // response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UserManagementLog.ListUsersFailed(logger, ex);
            return TypedResults.Problem(
                title: "User listing failed",
                detail: "An internal error occurred while listing users.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<UserResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetUser(
            string id,
            [FromServices] IUserStore store,
            [FromServices] ILogger<UserManagementEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var user = await store.GetUserAsync(id, context.RequestAborted);
            if (user == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("User not found"));
            }

            return TypedResults.Ok(ApiResponse<UserResponse>.CreateSuccess(ToResponse(user)));
        }
        // Intentional catch-all request-handling boundary: this is the user
        // retrieval endpoint; the failure is logged and mapped to a generic
        // error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UserManagementLog.GetUserFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "User retrieval failed",
                detail: "An internal error occurred while retrieving the user.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<UserResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateUserRoles(
            string id,
            UpdateUserRolesRequest request,
            [FromServices] IUserStore store,
            [FromServices] ILogger<UserManagementEndpointsLog> logger,
            HttpContext context)
    {
        if (request.Roles is null || request.Roles.Any(static role =>
            role is not null && role.Trim().Length > MaxRoleNameLength))
        {
            return TypedResults.Problem(
                title: "Invalid user roles",
                detail: $"Role names must be at most {MaxRoleNameLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            var updated = await store.UpdateUserRolesAsync(id, request.Roles, context.RequestAborted);
            if (updated == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("User not found"));
            }

            UserManagementLog.UserRolesUpdated(logger, id, request.Roles.Count);
            return TypedResults.Ok(ApiResponse<UserResponse>.CreateSuccess(ToResponse(updated)));
        }
        // Intentional catch-all request-handling boundary: this is the user
        // role update endpoint; the failure is logged and mapped to a generic
        // error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UserManagementLog.UpdateUserRolesFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "User role update failed",
                detail: "An internal error occurred while updating user roles.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<object>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleDeleteUser(
            string id,
            [FromServices] IUserStore store,
            [FromServices] ILogger<UserManagementEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var existing = await store.GetUserAsync(id, context.RequestAborted).ConfigureAwait(false);
            var deleted = await store.DeprovisionUserAsync(id, context.RequestAborted);
            if (!deleted)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("User not found"));
            }

            await PortalOAuthRefreshRevoker.RevokeManagedUserAsync(
                context.RequestServices.GetService<PortalOAuthStore>(),
                existing,
                context.RequestAborted).ConfigureAwait(false);
            UserManagementLog.UserDeprovisioned(logger, id);
            return TypedResults.Ok(ApiResponse<object>.SuccessWithMessage("User deprovisioned"));
        }
        // Intentional catch-all request-handling boundary: this is the user
        // deprovisioning endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UserManagementLog.DeprovisionUserFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "User deprovisioning failed",
                detail: "An internal error occurred while deprovisioning the user.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<EffectivePermissionsResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetEffectivePermissions(
            string id,
            [FromServices] IUserStore userStore,
            [FromServices] IRoleStore roleStore,
            [FromServices] ILogger<UserManagementEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var user = await userStore.GetUserAsync(id, context.RequestAborted);
            if (user == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("User not found"));
            }

            var effective = await roleStore.GetEffectivePermissionsAsync(id, user.Roles, context.RequestAborted);

            var response = new EffectivePermissionsResponse
            {
                UserId = effective.UserId,
                Roles = effective.Roles,
                Permissions = effective.Permissions.Select(p => new PermissionGrantResponse
                {
                    Service = p.Service,
                    Layer = p.Layer,
                    Operation = p.Operation,
                }).ToList(),
                ResolvedAt = effective.ResolvedAt,
            };

            UserManagementLog.EffectivePermissionsResolved(logger, id, response.Permissions.Count);
            return TypedResults.Ok(ApiResponse<EffectivePermissionsResponse>.CreateSuccess(response));
        }
        // Intentional catch-all request-handling boundary: this is the
        // effective-permissions resolution endpoint; the failure is logged and
        // mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UserManagementLog.ResolveEffectivePermissionsFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Effective permissions resolution failed",
                detail: "An internal error occurred while resolving effective permissions.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
