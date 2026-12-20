// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Server.Features.Infrastructure.Validation;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

// A field-mask policy hides the named attributes from query output for the matching role.
internal static partial class FieldMaskPolicyEndpoints
{
    internal sealed class FieldMaskPolicyEndpointsLog;

    internal static partial class FieldMaskPolicyLog
    {
        [LoggerMessage(EventId = 4550, Level = LogLevel.Information, Message = "Listed {Count} field-mask policies")]
        public static partial void PoliciesListed(ILogger logger, int count);

        [LoggerMessage(EventId = 4551, Level = LogLevel.Information,
            Message = "Created field-mask policy {PolicyId} for role '{Role}' on {Service}/{Layer} attribute '{Attribute}'")]
        public static partial void PolicyCreated(ILogger logger, Guid policyId, string role, string service, string layer, string attribute);

        [LoggerMessage(EventId = 4552, Level = LogLevel.Information, Message = "Deleted field-mask policy {PolicyId}")]
        public static partial void PolicyDeleted(ILogger logger, Guid policyId);

        [LoggerMessage(EventId = 4553, Level = LogLevel.Error, Message = "Field-mask policy operation failed")]
        public static partial void OperationFailed(ILogger logger, Exception exception);
    }

    public static void MapFieldMaskPolicyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/field-mask-policies")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "FieldMask")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        var list = AdminHttpOperationRouteBinding.ForAccess("admin.field-mask-policy.list", "/field-mask-policies");
        group.MapMethods(list.RoutePattern, list.Methods, HandleListPolicies)
            .WithAdminOperation(list.Definition).WithDisplayName("List Field-Mask Policies");

        var create = AdminHttpOperationRouteBinding.ForAccess("admin.field-mask-policy.create", "/field-mask-policies");
        group.MapMethods(create.RoutePattern, create.Methods, HandleCreatePolicy)
            .WithAdminOperation(create.Definition).WithDisplayName("Create Field-Mask Policy")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);

        var get = AdminHttpOperationRouteBinding.ForAccess("admin.field-mask-policy.get", "/field-mask-policies", "/{id:guid}");
        group.MapMethods(get.RoutePattern, get.Methods, HandleGetPolicy)
            .WithAdminOperation(get.Definition).WithDisplayName("Get Field-Mask Policy");

        var delete = AdminHttpOperationRouteBinding.ForAccess("admin.field-mask-policy.delete", "/field-mask-policies", "/{id:guid}");
        group.MapMethods(delete.RoutePattern, delete.Methods, HandleDeletePolicy)
            .WithAdminOperation(delete.Definition).WithDisplayName("Delete Field-Mask Policy")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);
    }

    private static FieldMaskPolicyResponse ToResponse(FieldMaskPolicy p) => new()
    {
        PolicyId = p.PolicyId,
        Role = p.Role,
        Service = p.Service,
        Layer = p.Layer,
        Attribute = p.Attribute,
        Description = p.Description,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
    };

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<FieldMaskPolicyResponse>>>, ProblemHttpResult>>
        HandleListPolicies(
            [FromServices] IFieldMaskPolicyStore store,
            [FromServices] ILogger<FieldMaskPolicyEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var policies = await store.ListPoliciesAsync(context.RequestAborted);
            var response = policies.Select(ToResponse).ToList();
            FieldMaskPolicyLog.PoliciesListed(logger, response.Count);
            IReadOnlyList<FieldMaskPolicyResponse> readOnly = response.AsReadOnly();
            return TypedResults.Ok(ApiResponse<IReadOnlyList<FieldMaskPolicyResponse>>.CreateSuccess(readOnly));
        }
        // Intentional broad catch: this is the request-handling boundary for the field-mask policy
        // list endpoint; the failure is logged and mapped to a generic problem response below.
        catch (Exception ex) when (ex is not OutOfMemoryException
            && !(ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested))
        {
            FieldMaskPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "Field-mask policy listing failed",
                detail: "An internal error occurred while listing field-mask policies.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<FieldMaskPolicyResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetPolicy(
            Guid id,
            [FromServices] IFieldMaskPolicyStore store,
            [FromServices] ILogger<FieldMaskPolicyEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var policy = await store.GetPolicyAsync(id, context.RequestAborted);
            if (policy is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Field-mask policy not found"));
            }

            return TypedResults.Ok(ApiResponse<FieldMaskPolicyResponse>.CreateSuccess(ToResponse(policy)));
        }
        // Intentional broad catch: this is the request-handling boundary for the field-mask policy
        // get endpoint; the failure is logged and mapped to a generic problem response below.
        catch (Exception ex) when (ex is not OutOfMemoryException
            && !(ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested))
        {
            FieldMaskPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "Field-mask policy retrieval failed",
                detail: "An internal error occurred while retrieving the field-mask policy.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    internal static async Task<Results<Created<ApiResponse<FieldMaskPolicyResponse>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleCreatePolicy(
            CreateFieldMaskPolicyRequest request,
            [FromServices] IFieldMaskPolicyStore store,
            [FromServices] ReadPolicyEnforceabilityChecker enforceability,
            [FromServices] ILogger<FieldMaskPolicyEndpointsLog> logger,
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

            var target = new FieldMaskTarget(request.Service.Trim(), request.Layer.Trim(), request.Attribute.Trim());
            if (await FindRefusalAsync(target, enforceability, context.RequestAborted) is { } refusal)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(refusal));
            }

            var policy = new FieldMaskPolicy
            {
                Role = request.Role.Trim(),
                Service = target.Service,
                Layer = target.Layer,
                Attribute = target.Attribute,
                Description = request.Description,
            };

            var created = await store.CreatePolicyAsync(policy, context.RequestAborted);
            await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(context).ConfigureAwait(false);
            FieldMaskPolicyLog.PolicyCreated(logger, created.PolicyId, created.Role, created.Service, created.Layer, created.Attribute);
            return TypedResults.Created(
                $"/api/v1/admin/field-mask-policies/{created.PolicyId}",
                ApiResponse<FieldMaskPolicyResponse>.CreateSuccess(ToResponse(created)));
        }
        catch (InvalidOperationException ex)
        {
            // Duplicate scope (unique-constraint violation) is a client error.
            return TypedResults.BadRequest(ApiResponse<object>.Failure(ex.Message));
        }
        // Intentional broad catch: this is the request-handling boundary for the field-mask policy
        // create endpoint (after the more specific InvalidOperationException case above); the
        // failure is logged and mapped to a generic problem response below.
        catch (Exception ex) when (ex is not OutOfMemoryException
            && !(ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested))
        {
            FieldMaskPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "Field-mask policy creation failed",
                detail: "An internal error occurred while creating the field-mask policy.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    // A policy a targeted layer's provider cannot enforce would only surface later as refused reads of that layer.
    private static async Task<string?> FindRefusalAsync(
        FieldMaskTarget target,
        ReadPolicyEnforceabilityChecker enforceability,
        CancellationToken cancellationToken)
    {
        var unenforceable = await enforceability.FindUnenforceableTargetAsync(target.Service, target.Layer, cancellationToken);
        if (unenforceable is not null)
        {
            return $"This policy targets layer '{unenforceable.LayerName}', which is served by the '{unenforceable.ProviderName}' provider. " +
                "That provider cannot enforce field-mask policies. Scope the policy to layers served by a provider that enforces them.";
        }

        if (await enforceability.FindUnknownTargetAsync(target, cancellationToken) is { } unknownTarget)
        {
            return unknownTarget;
        }

        var identifiedLayer = await enforceability.FindLayerIdentifiedByMaskedFieldAsync(target, cancellationToken);
        return identifiedLayer is null
            ? null
            : $"Field '{target.Attribute}' is the object ID field of layer '{identifiedLayer}' and cannot be masked: " +
                "clients need it to identify, page and edit features. Restrict access to the layer instead.";
    }

    private static async Task<Results<Ok<ApiResponse<object>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleDeletePolicy(
            Guid id,
            [FromServices] IFieldMaskPolicyStore store,
            [FromServices] ILogger<FieldMaskPolicyEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var deleted = await store.DeletePolicyAsync(id, context.RequestAborted);
            if (!deleted)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("Field-mask policy not found"));
            }

            await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(context).ConfigureAwait(false);
            FieldMaskPolicyLog.PolicyDeleted(logger, id);
            return TypedResults.Ok(ApiResponse<object>.SuccessWithMessage("Field-mask policy deleted"));
        }
        // Intentional broad catch: this is the request-handling boundary for the field-mask policy
        // delete endpoint; the failure is logged and mapped to a generic problem response below.
        catch (Exception ex) when (ex is not OutOfMemoryException
            && !(ex is OperationCanceledException && context.RequestAborted.IsCancellationRequested))
        {
            FieldMaskPolicyLog.OperationFailed(logger, ex);
            return TypedResults.Problem(
                title: "Field-mask policy deletion failed",
                detail: "An internal error occurred while deleting the field-mask policy.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
