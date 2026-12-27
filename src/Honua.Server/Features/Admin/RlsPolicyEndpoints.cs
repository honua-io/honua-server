// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Server.Features.Infrastructure.Validation;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Authorization.Services;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class RlsPolicyEndpoints
{
    internal sealed class RlsPolicyEndpointsLog;

    internal static partial class RlsPolicyLog
    {
        [LoggerMessage(EventId = 4540, Level = LogLevel.Information, Message = "Listed {Count} RLS policies")]
        public static partial void PoliciesListed(ILogger logger, int count);

        [LoggerMessage(EventId = 4541, Level = LogLevel.Information,
            Message = "Created RLS policy {PolicyId} for role '{Role}' on {Service}/{Layer}")]
        public static partial void PolicyCreated(ILogger logger, Guid policyId, string role, string service, string layer);

        [LoggerMessage(EventId = 4542, Level = LogLevel.Information, Message = "Deleted RLS policy {PolicyId}")]
        public static partial void PolicyDeleted(ILogger logger, Guid policyId);

        [LoggerMessage(EventId = 4543, Level = LogLevel.Error, Message = "RLS policy operation failed")]
        public static partial void OperationFailed(ILogger logger, Exception exception);
    }

    public static void MapRlsPolicyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/rls-policies")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "RLS")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        var list = AdminHttpOperationRouteBinding.ForAccess("admin.rls-policy.list", "/rls-policies");
        group.MapMethods(list.RoutePattern, list.Methods, HandleListPolicies)
            .WithAdminOperation(list.Definition).WithDisplayName("List RLS Policies");

        var create = AdminHttpOperationRouteBinding.ForAccess("admin.rls-policy.create", "/rls-policies");
        group.MapMethods(create.RoutePattern, create.Methods, HandleCreatePolicy)
            .WithAdminOperation(create.Definition).WithDisplayName("Create RLS Policy")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);

        var get = AdminHttpOperationRouteBinding.ForAccess("admin.rls-policy.get", "/rls-policies", "/{id:guid}");
        group.MapMethods(get.RoutePattern, get.Methods, HandleGetPolicy)
            .WithAdminOperation(get.Definition).WithDisplayName("Get RLS Policy");

        var delete = AdminHttpOperationRouteBinding.ForAccess("admin.rls-policy.delete", "/rls-policies", "/{id:guid}");
        group.MapMethods(delete.RoutePattern, delete.Methods, HandleDeletePolicy)
            .WithAdminOperation(delete.Definition).WithDisplayName("Delete RLS Policy")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);
    }

    private static RlsPolicyResponse ToResponse(RlsPolicy p) => new()
    {
        PolicyId = p.PolicyId,
        Role = p.Role,
        Service = p.Service,
        Layer = p.Layer,
        Attribute = p.Attribute,
        ClaimType = p.ClaimType,
        Comparison = p.Comparison == RlsComparison.Equals ? "equals" : "in",
        FilterExpression = p.FilterExpression,
        AreaGeometry = p.AreaGeometry,
        Description = p.Description,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
    };

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<RlsPolicyResponse>>>, ProblemHttpResult>>
        HandleListPolicies(
            [FromServices] IRlsPolicyStore store,
            [FromServices] ILogger<RlsPolicyEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var policies = await store.ListPoliciesAsync(context.RequestAborted);
            var response = policies.Select(ToResponse).ToList();
            RlsPolicyLog.PoliciesListed(logger, response.Count);
            IReadOnlyList<RlsPolicyResponse> readOnly = response.AsReadOnly();
            return TypedResults.Ok(ApiResponse<IReadOnlyList<RlsPolicyResponse>>.CreateSuccess(readOnly));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and maps any failure
            // to a generic problem response below.
            RlsPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "RLS policy listing failed",
                detail: "An internal error occurred while listing RLS policies.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<RlsPolicyResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetPolicy(
            Guid id,
            [FromServices] IRlsPolicyStore store,
            [FromServices] ILogger<RlsPolicyEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var policy = await store.GetPolicyAsync(id, context.RequestAborted);
            if (policy is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("RLS policy not found"));
            }

            return TypedResults.Ok(ApiResponse<RlsPolicyResponse>.CreateSuccess(ToResponse(policy)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and maps any failure
            // to a generic problem response below.
            RlsPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "RLS policy retrieval failed",
                detail: "An internal error occurred while retrieving the RLS policy.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    internal static async Task<Results<Created<ApiResponse<RlsPolicyResponse>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleCreatePolicy(
            CreateRlsPolicyRequest request,
            [FromServices] IRlsPolicyStore store,
            [FromServices] ReadPolicyEnforceabilityChecker enforceability,
            [FromServices] IFilterExpressionService filters,
            [FromServices] ILogger<RlsPolicyEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var validationResults = new List<ValidationResult>();
            if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
            {
                var errors = string.Join(", ", validationResults.Select(r => r.ErrorMessage));
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"Validation failed: {errors}"));
            }

            if (!TryParseComparison(request.Comparison, out var comparison))
            {
                return TypedResults.BadRequest(
                    ApiResponse<object>.Failure("Comparison must be 'in' or 'equals'."));
            }

            try
            {
                RlsPolicyRestrictions.Parse(filters, request.FilterExpression, request.AreaGeometry, "geometry");
            }
            catch (ArgumentException)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "Policy restrictions must contain a valid filter and a nonempty WGS84 polygon or multipolygon."));
            }

            var target = new FieldMaskTarget(request.Service.Trim(), request.Layer.Trim(), request.Attribute.Trim());

            // Refuse a policy that a targeted layer's provider cannot enforce; accepting it would
            // only surface later as refused reads of that layer.
            var unenforceable = await enforceability.FindUnenforceableTargetAsync(
                target.Service,
                target.Layer,
                context.RequestAborted);
            if (unenforceable is not null)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    $"This policy targets layer '{unenforceable.LayerName}', which is served by the '{unenforceable.ProviderName}' provider. " +
                    "That provider cannot enforce row-level security policies. Scope the policy to layers served by a provider that enforces them."));
            }

            if (await enforceability.FindUnknownTargetAsync(target, context.RequestAborted) is { } unknownTarget)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(unknownTarget));
            }

            if (await enforceability.FindNonFilterableNamedTargetAsync(
                    target.Service,
                    target.Layer,
                    context.RequestAborted) is { } nonFilterable)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    $"This policy targets '{nonFilterable.Metadata.Name}' ({nonFilterable.Type}), which does not enforce row-level security policies. Scope the policy to feature layers or tables."));
            }

            var policy = new RlsPolicy
            {
                Role = request.Role.Trim(),
                Service = target.Service,
                Layer = target.Layer,
                Attribute = target.Attribute,
                ClaimType = request.ClaimType.Trim(),
                Comparison = comparison,
                FilterExpression = request.FilterExpression,
                AreaGeometry = request.AreaGeometry,
                Description = request.Description,
            };

            var created = await store.CreatePolicyAsync(policy, context.RequestAborted);
            await ResponseCacheUtilities.InvalidateAfterReadPolicyChangeAsync(context).ConfigureAwait(false);
            RlsPolicyLog.PolicyCreated(logger, created.PolicyId, created.Role, created.Service, created.Layer);
            return TypedResults.Created(
                $"/api/v1/admin/rls-policies/{created.PolicyId}",
                ApiResponse<RlsPolicyResponse>.CreateSuccess(ToResponse(created)));
        }
        catch (DuplicateReadPolicyException ex)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(ex.Message));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and maps any failure
            // to a generic problem response below.
            RlsPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "RLS policy creation failed",
                detail: "An internal error occurred while creating the RLS policy.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<object>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleDeletePolicy(
            Guid id,
            [FromServices] IRlsPolicyStore store,
            [FromServices] ILogger<RlsPolicyEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var deleted = await store.DeletePolicyAsync(id, context.RequestAborted);
            if (!deleted)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("RLS policy not found"));
            }

            await ResponseCacheUtilities.InvalidateAfterReadPolicyChangeAsync(context).ConfigureAwait(false);
            RlsPolicyLog.PolicyDeleted(logger, id);
            return TypedResults.Ok(ApiResponse<object>.SuccessWithMessage("RLS policy deleted"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all request-handling boundary: logs and maps any failure
            // to a generic problem response below.
            RlsPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "RLS policy deletion failed",
                detail: "An internal error occurred while deleting the RLS policy.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static bool TryParseComparison(string? value, out RlsComparison comparison)
    {
        comparison = RlsComparison.In;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "in":
                comparison = RlsComparison.In;
                return true;
            case "equals":
            case "eq":
            case "=":
                comparison = RlsComparison.Equals;
                return true;
            default:
                return false;
        }
    }
}
