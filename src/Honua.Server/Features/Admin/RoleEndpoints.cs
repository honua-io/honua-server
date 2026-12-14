// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Asp.Versioning.Builder;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Server.Features.Console;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class RoleEndpoints
{
    private const string ConsoleAccessService = ConsoleAccessEndpoints.ConsoleAccessService;
    private const string EnvironmentMembershipOperation = ConsoleAccessEndpoints.EnvironmentMembershipOperation;
    internal sealed class RoleEndpointsLog;

    internal static partial class RoleLog
    {
        [LoggerMessage(EventId = 4530, Level = LogLevel.Information,
            Message = "Listed {Count} roles")]
        public static partial void RolesListed(ILogger logger, int count);

        [LoggerMessage(EventId = 4531, Level = LogLevel.Information,
            Message = "Created role '{Name}' with ID {RoleId}")]
        public static partial void RoleCreated(ILogger logger, string name, Guid roleId);

        [LoggerMessage(EventId = 4532, Level = LogLevel.Information,
            Message = "Deleted role {RoleId}")]
        public static partial void RoleDeleted(ILogger logger, Guid roleId);

        [LoggerMessage(EventId = 4533, Level = LogLevel.Information,
            Message = "Updated permissions for role {RoleId}: {Count} grants")]
        public static partial void PermissionsUpdated(ILogger logger, Guid roleId, int count);
    }

    public static void MapRoleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/roles")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Roles")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        var list = AdminHttpOperationRouteBinding.ForAccess("admin.role.list", "/roles");
        group.MapMethods(list.RoutePattern, list.Methods, HandleListRoles)
            .WithAdminOperation(list.Definition).WithDisplayName("List Roles");

        // Role definitions decide what every holder of the role may do. Assigning a role to a user
        // already needs credential-management authority, so defining what it grants does too.
        var create = AdminHttpOperationRouteBinding.ForAccess("admin.role.create", "/roles");
        group.MapMethods(create.RoutePattern, create.Methods, HandleCreateRole)
            .WithAdminOperation(create.Definition).WithDisplayName("Create Role")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .RequireCredentialManagementAuthority();

        var get = AdminHttpOperationRouteBinding.ForAccess("admin.role.get", "/roles", "/{id:guid}");
        group.MapMethods(get.RoutePattern, get.Methods, HandleGetRole)
            .WithAdminOperation(get.Definition).WithDisplayName("Get Role");

        var update = AdminHttpOperationRouteBinding.ForAccess("admin.role.update", "/roles", "/{id:guid}");
        group.MapMethods(update.RoutePattern, update.Methods, HandleUpdateRole)
            .WithAdminOperation(update.Definition).WithDisplayName("Update Role")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .RequireCredentialManagementAuthority();

        var delete = AdminHttpOperationRouteBinding.ForAccess("admin.role.delete", "/roles", "/{id:guid}");
        group.MapMethods(delete.RoutePattern, delete.Methods, HandleDeleteRole)
            .WithAdminOperation(delete.Definition).WithDisplayName("Delete Role")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .RequireCredentialManagementAuthority();

        MapPermissionEndpoints(group);
    }

    private static void MapPermissionEndpoints(IVersionedEndpointRouteBuilder group)
    {
        var getPermissions = AdminHttpOperationRouteBinding.ForAccess("admin.role.permissions.get", "/roles", "/{id:guid}/permissions");
        group.MapMethods(getPermissions.RoutePattern, getPermissions.Methods, HandleGetPermissions)
            .WithAdminOperation(getPermissions.Definition).WithDisplayName("Get Role Permissions");

        var setPermissions = AdminHttpOperationRouteBinding.ForAccess("admin.role.permissions.set", "/roles", "/{id:guid}/permissions");
        group.MapMethods(setPermissions.RoutePattern, setPermissions.Methods, HandleSetPermissions)
            .WithAdminOperation(setPermissions.Definition).WithDisplayName("Set Role Permissions")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .RequireCredentialManagementAuthority();
    }

    private static RoleResponse ToResponse(RoleDefinition r) => new()
    {
        RoleId = r.RoleId,
        Name = r.Name,
        Description = r.Description,
        IsBuiltIn = r.IsBuiltIn,
        Permissions = r.Permissions.Select(p => new PermissionGrantResponse
        {
            Service = p.Service,
            Layer = p.Layer,
            Operation = p.Operation,
        }).ToList(),
        CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt,
    };

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<RoleResponse>>>, ProblemHttpResult>>
        HandleListRoles(
            [FromServices] IRoleStore store,
            [FromServices] ILogger<RoleEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var roles = await store.ListRolesAsync(context.RequestAborted);
            var response = roles.Select(ToResponse).ToList();
            RoleLog.RolesListed(logger, response.Count);
            IReadOnlyList<RoleResponse> readOnly = response.AsReadOnly();
            return TypedResults.Ok(ApiResponse<IReadOnlyList<RoleResponse>>.CreateSuccess(readOnly));
        }
        // Intentional catch-all request-handling boundary: this is the role
        // listing endpoint; the failure is logged and mapped to a generic error
        // response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RoleLog.ListRolesFailed(logger, ex);
            return TypedResults.Problem(
                title: "Role listing failed",
                detail: "An internal error occurred while listing roles.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Created<ApiResponse<RoleResponse>>, BadRequest<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult>>
        HandleCreateRole(
            CreateRoleRequest request,
            [FromServices] IRoleStore store,
            [FromServices] ILogger<RoleEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            if (CreateRequestError(request) is { } error)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(error));
            }

            var role = new RoleDefinition { Name = request.Name, Description = request.Description };
            var created = await store.CreateRoleAsync(role, context.RequestAborted);

            RoleLog.RoleCreated(logger, created.Name, created.RoleId);
            return TypedResults.Created($"/api/v1/admin/roles/{created.RoleId}",
                ApiResponse<RoleResponse>.CreateSuccess(ToResponse(created)));
        }
        catch (RoleNameConflictException)
        {
            return TypedResults.Conflict(ApiResponse<object>.Failure($"A role named '{request.Name}' already exists."));
        }
        // Intentional catch-all request-handling boundary: this is the role
        // creation endpoint; the failure is logged and mapped to a generic error
        // response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RoleLog.CreateRoleFailed(logger, ex);
            return TypedResults.Problem(
                title: "Role creation failed",
                detail: "An internal error occurred while creating the role.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static string? CreateRequestError(CreateRoleRequest request)
        => AdminRequestValidation.DataAnnotationError(request)
            ?? TextError(request.Name, request.Description)
            ?? (ReservedRoleNames.Contains(request.Name) ? ReservedRoleNames.Refusal(request.Name) : null);

    private static string? UpdateRequestError(UpdateRoleRequest request)
        => AdminRequestValidation.DataAnnotationError(request) ?? TextError(request.Name, request.Description);

    // PostgreSQL text cannot hold NUL, and control characters in a role name break audit logs and role claims.
    private static string? TextError(string? name, string? description)
    {
        if (name is not null && name.Any(char.IsControl))
        {
            return "Validation failed: name must not contain control characters.";
        }

        return description is not null && description.Any(static c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'))
            ? "Validation failed: description must not contain control characters other than tabs and line breaks."
            : null;
    }

    private static async Task<Results<Ok<ApiResponse<RoleResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetRole(
            Guid id,
            [FromServices] IRoleStore store,
            [FromServices] ILogger<RoleEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var role = await store.GetRoleAsync(id, context.RequestAborted);
            if (role == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Role not found"));
            }

            return TypedResults.Ok(ApiResponse<RoleResponse>.CreateSuccess(ToResponse(role)));
        }
        // Intentional catch-all request-handling boundary: this is the role
        // retrieval endpoint; the failure is logged and mapped to a generic
        // error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RoleLog.GetRoleFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Role retrieval failed",
                detail: "An internal error occurred while retrieving the role.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<RoleResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateRole(
            Guid id,
            UpdateRoleRequest request,
            [FromServices] IRoleStore store,
            [FromServices] ILogger<RoleEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            if (UpdateRequestError(request) is { } error)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(error));
            }

            var existing = await store.GetRoleAsync(id, context.RequestAborted);
            if (existing == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Role not found"));
            }

            if (request.Name is not null &&
                !string.Equals(request.Name, existing.Name, StringComparison.Ordinal))
            {
                return TypedResults.BadRequest(
                    ApiResponse<object>.Failure("Role names cannot be changed after creation."));
            }

            var updated = new RoleDefinition
            {
                RoleId = existing.RoleId,
                Name = existing.Name,
                Description = request.Description ?? existing.Description,
                IsBuiltIn = existing.IsBuiltIn,
                Permissions = existing.Permissions,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            var result = await store.UpdateRoleAsync(updated, context.RequestAborted);
            return TypedResults.Ok(ApiResponse<RoleResponse>.CreateSuccess(ToResponse(result!)));
        }
        // Intentional catch-all request-handling boundary: this is the role
        // update endpoint; the failure is logged and mapped to a generic error
        // response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RoleLog.UpdateRoleFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Role update failed",
                detail: "An internal error occurred while updating the role.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<object>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleDeleteRole(
            Guid id,
            [FromServices] IRoleStore store,
            [FromServices] ILogger<RoleEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var deleted = await store.DeleteRoleAsync(id, context.RequestAborted);
            if (!deleted)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Role not found or is a built-in role"));
            }

            RoleLog.RoleDeleted(logger, id);
            return TypedResults.Ok(ApiResponse<object>.SuccessWithMessage("Role deleted"));
        }
        // Intentional catch-all request-handling boundary: this is the role
        // deletion endpoint; the failure is logged and mapped to a generic error
        // response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RoleLog.DeleteRoleFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Role deletion failed",
                detail: "An internal error occurred while deleting the role.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<PermissionGrantResponse>>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetPermissions(
            Guid id,
            [FromServices] IRoleStore store,
            [FromServices] ILogger<RoleEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var role = await store.GetRoleAsync(id, context.RequestAborted);
            if (role == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Role not found"));
            }

            var permissions = await store.GetPermissionsAsync(id, context.RequestAborted);
            var response = permissions.Select(p => new PermissionGrantResponse
            {
                Service = p.Service,
                Layer = p.Layer,
                Operation = p.Operation,
            }).ToList();

            IReadOnlyList<PermissionGrantResponse> readOnly = response.AsReadOnly();
            return TypedResults.Ok(ApiResponse<IReadOnlyList<PermissionGrantResponse>>.CreateSuccess(readOnly));
        }
        // Intentional catch-all request-handling boundary: this is the role
        // permission retrieval endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RoleLog.GetPermissionsFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Permission retrieval failed",
                detail: "An internal error occurred while retrieving permissions.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<PermissionGrantResponse>>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleSetPermissions(
            Guid id,
            SetPermissionsRequest request,
            [FromServices] IRoleStore store,
            [FromServices] ILogger<RoleEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var role = await store.GetRoleAsync(id, context.RequestAborted);
            if (role == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Role not found"));
            }

            if (role.IsBuiltIn || ReservedRoleNames.Contains(role.Name))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(ReservedRoleNames.Refusal(role.Name)));
            }

            var snapshot = await context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>()
                .GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            if (RoleGrantVocabulary.Refusal(request.Permissions, snapshot) is { } grantRefusal)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(grantRefusal));
            }

            var grants = request.Permissions.Select(p => new PermissionGrant
            {
                Service = p.Service,
                Layer = p.Layer,
                Operation = p.Operation,
            }).ToList();

            // Console-created roles encode their Environment ownership as a reserved
            // grant. The generic permission editor replaces authorizing grants, but
            // must not strip this stable ownership metadata.
            grants.AddRange(role.Permissions.Where(static grant =>
                string.Equals(grant.Service, ConsoleAccessService, StringComparison.OrdinalIgnoreCase)
                && string.Equals(grant.Operation, EnvironmentMembershipOperation, StringComparison.Ordinal)));

            var result = await store.SetPermissionsAsync(id, grants, context.RequestAborted);

            var response = result.Select(p => new PermissionGrantResponse
            {
                Service = p.Service,
                Layer = p.Layer,
                Operation = p.Operation,
            }).ToList();

            RoleLog.PermissionsUpdated(logger, id, response.Count);
            IReadOnlyList<PermissionGrantResponse> readOnly = response.AsReadOnly();
            return TypedResults.Ok(ApiResponse<IReadOnlyList<PermissionGrantResponse>>.CreateSuccess(readOnly));
        }
        // Intentional catch-all request-handling boundary: this is the role
        // permission update endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RoleLog.SetPermissionsFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "Permission update failed",
                detail: "An internal error occurred while updating permissions.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
