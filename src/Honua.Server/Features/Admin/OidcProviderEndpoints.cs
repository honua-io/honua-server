// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Asp.Versioning.Builder;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Licensing.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Features.Operations;

namespace Honua.Server.Features.Admin;

internal static partial class OidcProviderEndpoints
{
    private const string ProviderSettingsName = "OIDC providers";
    private const string ConcurrentChangeMessage = "Another administrator changed this provider at the same time; read it again and retry.";

    internal sealed class OidcProviderEndpointsLog;

    internal static partial class OidcProviderLog
    {
        [LoggerMessage(EventId = 4560, Level = LogLevel.Information,
            Message = "Listed {Count} OIDC providers")]
        public static partial void ProvidersListed(ILogger logger, int count);

        [LoggerMessage(EventId = 4561, Level = LogLevel.Information,
            Message = "Created OIDC provider '{Name}' with ID {ProviderId}")]
        public static partial void ProviderCreated(ILogger logger, string name, Guid providerId);

        [LoggerMessage(EventId = 4562, Level = LogLevel.Information,
            Message = "Deleted OIDC provider {ProviderId}")]
        public static partial void ProviderDeleted(ILogger logger, Guid providerId);

        [LoggerMessage(EventId = 4563, Level = LogLevel.Information,
            Message = "Tested OIDC provider {ProviderId}: Reachable={IsReachable}")]
        public static partial void ProviderTested(ILogger logger, Guid providerId, bool isReachable);
    }

    public static void MapOidcProviderEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/oidc/providers")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "OIDC")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority()
            // OIDC provider configuration is the Pro identity.oidc surface (ADR-0024
            // Identity tier — "no SSO tax for one provider"), mirroring the SAML/SCIM
            // gate shape. Configuring a second provider additionally requires the Enterprise
            // identity.oidc-multi-provider entitlement; that check runs first for creates that
            // would grow the store beyond one provider so the 402 names the entitlement that
            // is actually being exceeded. The JWT bearer / token-validation pipeline
            // (OidcAuthenticationExtensions) is deliberately NOT gated: token validation for
            // already-configured providers keeps working regardless of edition.
            .AddEndpointFilter(ApplyProviderEntitlementGatesAsync);

        var list = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.list", "/oidc/providers");
        group.MapMethods(list.RoutePattern, list.Methods, HandleListProviders)
            .WithAdminOperation(list.Definition).WithDisplayName("List OIDC Providers");

        var create = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.create", "/oidc/providers");
        group.MapMethods(create.RoutePattern, create.Methods, HandleCreateProvider)
            .WithAdminOperation(create.Definition).WithDisplayName("Create OIDC Provider")
            .Produces<ApiResponse<OidcProviderResponse>>(StatusCodes.Status201Created)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .RequireAdminCredentialManagementAuthorization()
            .RefuseWhenProcessLocalOnSeveralTasks<IOidcProviderStore, InMemoryOidcProviderStore>(ProviderSettingsName)
            .WithMetadata(CreateProviderRoute.Instance);

        var get = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.get", "/oidc/providers", "/{id:guid}");
        group.MapMethods(get.RoutePattern, get.Methods, HandleGetProvider)
            .WithAdminOperation(get.Definition).WithDisplayName("Get OIDC Provider");

        var update = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.update", "/oidc/providers", "/{id:guid}");
        group.MapMethods(update.RoutePattern, update.Methods, HandleUpdateProvider)
            .WithAdminOperation(update.Definition).WithDisplayName("Update OIDC Provider")
            .RequireAdminCredentialManagementAuthorization()
            .RefuseWhenProcessLocalOnSeveralTasks<IOidcProviderStore, InMemoryOidcProviderStore>(ProviderSettingsName);

        var delete = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.delete", "/oidc/providers", "/{id:guid}");
        group.MapMethods(delete.RoutePattern, delete.Methods, HandleDeleteProvider)
            .WithAdminOperation(delete.Definition).WithDisplayName("Delete OIDC Provider")
            .RequireAdminCredentialManagementAuthorization()
            .RefuseWhenProcessLocalOnSeveralTasks<IOidcProviderStore, InMemoryOidcProviderStore>(ProviderSettingsName);

        var test = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.test", "/oidc/providers", "/{id:guid}/test");
        group.MapMethods(test.RoutePattern, test.Methods, HandleTestProvider)
            .WithAdminOperation(test.Definition).WithDisplayName("Test OIDC Provider Connection");

        MapProviderHistory(group);
    }

    private static void MapProviderHistory(IVersionedEndpointRouteBuilder group)
    {
        var revisions = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.revisions", "/oidc/providers", "/{id:guid}/revisions");
        group.MapMethods(revisions.RoutePattern, revisions.Methods, HandleListProviderRevisions)
            .WithAdminOperation(revisions.Definition).WithDisplayName("List OIDC Provider Revisions");

        var undo = AdminHttpOperationRouteBinding.ForAccess("admin.oidc-provider.undo", "/oidc/providers", "/{id:guid}/undo");
        group.MapMethods(undo.RoutePattern, undo.Methods, HandleUndoProviderChange)
            .WithAdminOperation(undo.Definition).WithDisplayName("Undo OIDC Provider Change")
            .RequireAdminCredentialManagementAuthorization()
            .RefuseWhenProcessLocalOnSeveralTasks<IOidcProviderStore, InMemoryOidcProviderStore>(ProviderSettingsName);
    }

    // The create route is marked in endpoint metadata because a trailing-slash test path still matches and a path-suffix check would classify it as a create.
    internal sealed class CreateProviderRoute
    {
        internal static readonly CreateProviderRoute Instance = new();
    }

    // Process-local stores need serialization; shared stores also enforce admission in PostgreSQL.
    private static readonly SemaphoreSlim ProviderCreationGate = new(1, 1);

    // A create past a single provider requires the multi-provider entitlement, and that check runs inside the creation lock.
    internal static async ValueTask<object?> ApplyProviderEntitlementGatesAsync(
        EndpointFilterInvocationContext invocationContext,
        EndpointFilterDelegate next)
    {
        var httpContext = invocationContext.HttpContext;
        var isCreate = httpContext.GetEndpoint()?.Metadata.GetMetadata<CreateProviderRoute>() is not null;
        if (!isCreate)
        {
            var readGate = RequireOidcAuthenticationEntitlement(httpContext);
            return readGate is null ? await next(invocationContext).ConfigureAwait(false) : readGate;
        }

        await ProviderCreationGate.WaitAsync(httpContext.RequestAborted).ConfigureAwait(false);
        try
        {
            var store = httpContext.RequestServices.GetRequiredService<IOidcProviderStore>();
            var existingCount = store is PostgresOidcProviderStore sharedStore
                ? await sharedStore.CountConfiguredProvidersAsync(httpContext.RequestAborted).ConfigureAwait(false)
                : (await store.ListProvidersAsync(httpContext.RequestAborted).ConfigureAwait(false)).Count;
            if (existingCount >= 1)
            {
                var multiProviderGate = LicenseGate.RequireEntitlement(
                    httpContext,
                    FeatureCatalog.OidcMultiProviderKey,
                    "OIDC multi-provider SSO");
                if (multiProviderGate is not null)
                {
                    return multiProviderGate;
                }
            }

            var gate = RequireOidcAuthenticationEntitlement(httpContext);
            return gate is null ? await next(invocationContext).ConfigureAwait(false) : gate;
        }
        finally
        {
            ProviderCreationGate.Release();
        }
    }

    private static IResult? RequireOidcAuthenticationEntitlement(HttpContext context)
        => LicenseGate.RequireEntitlement(
            context,
            FeatureCatalog.OidcAuthenticationKey,
            "OIDC authentication");

    private static Task<Results<Ok<ApiResponse<IReadOnlyList<SettingsRevisionResponse>>>, NotFound<ApiResponse<object>>, Conflict<ApiResponse<object>>>>
        HandleListProviderRevisions(Guid id, HttpContext context)
        => SettingsRevisionHandlers.ListAsync(ProviderDocument(id), context);

    // Undo never re-creates a deleted provider: a create must pass the multi-provider entitlement gate.
    private static Task<Results<Ok<ApiResponse<SettingsRevisionResponse>>, BadRequest<ApiResponse<object>>, Conflict<ApiResponse<object>>>>
        HandleUndoProviderChange(Guid id, UndoSettingsChangeRequest request, HttpContext context)
        => SettingsRevisionHandlers.UndoAsync(new(ProviderDocument(id), DeletedDocumentUndo.Refuse), request, context);

    private static async Task<string?> ValidateCreateProviderAsync(
        CreateOidcProviderRequest request,
        CancellationToken cancellationToken)
    {
        if (AdminRequestValidation.DataAnnotationError(request) is { } annotationError)
        {
            return annotationError;
        }

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl))
        {
            return "Validation failed: name must not be empty or contain control characters.";
        }

        return await ValidateAuthorityAsync(request.Authority, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ValidateUpdateProviderAsync(
        UpdateOidcProviderRequest request,
        CancellationToken cancellationToken)
    {
        if (AdminRequestValidation.DataAnnotationError(request) is { } annotationError)
        {
            return annotationError;
        }

        if (request.Name is not null && (string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl)))
        {
            return "Validation failed: name must not be empty or contain control characters.";
        }

        if (request.ClientId is not null && (string.IsNullOrWhiteSpace(request.ClientId) || request.ClientId.Any(char.IsControl)))
        {
            return "Validation failed: clientId must not be empty or contain control characters.";
        }

        return request.Authority is null
            ? null
            : await ValidateAuthorityAsync(request.Authority, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ValidateAuthorityAsync(string? authority, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(authority) || authority.Any(char.IsControl))
        {
            return "Validation failed: authority must be a valid HTTPS URL without control characters.";
        }

        // OpenID Connect Discovery 1.0: the issuer is an https URL with no query or fragment component.
        if (authority.AsSpan().IndexOfAny('?', '#') >= 0)
        {
            return "Validation failed: authority must not contain a query or fragment component.";
        }

        var ssrf = await OutboundHttpUrlValidator.ValidateAsync(authority, cancellationToken).ConfigureAwait(false);
        return !ssrf.IsValid && !ssrf.IsHostResolutionUnavailable
            ? $"Validation failed: authority {ssrf.ErrorMessage}"
            : null;
    }

    private static ConfigurationDocumentKey ProviderDocument(Guid id) => new(PostgresOidcProviderStore.DocumentKind, id.ToString("D"));

    private static OidcProviderResponse ToResponse(OidcProviderConfiguration p) => new()
    {
        ProviderId = p.ProviderId,
        Name = p.Name,
        ProviderType = p.ProviderType,
        Authority = p.Authority,
        ClientId = p.ClientId,
        Enabled = p.Enabled,
        IsHealthy = p.IsHealthy,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
        LastHealthCheck = p.LastHealthCheck,
    };

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<OidcProviderResponse>>>, ProblemHttpResult>>
        HandleListProviders(
            [FromServices] IOidcProviderStore store,
            [FromServices] ILogger<OidcProviderEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var providers = await store.ListProvidersAsync(context.RequestAborted);
            var response = providers.Select(ToResponse).ToList();
            OidcProviderLog.ProvidersListed(logger, response.Count);
            IReadOnlyList<OidcProviderResponse> readOnly = response.AsReadOnly();
            return TypedResults.Ok(ApiResponse<IReadOnlyList<OidcProviderResponse>>.CreateSuccess(readOnly));
        }
        // Intentional catch-all request-handling boundary: this is the OIDC
        // provider listing endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OidcProviderLog.ListProvidersFailed(logger, ex);
            return TypedResults.Problem(
                title: "OIDC provider listing failed",
                detail: "An internal error occurred while listing OIDC providers.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> HandleCreateProvider(
        CreateOidcProviderRequest request,
        [FromServices] IOidcProviderStore store,
        [FromServices] ILogger<OidcProviderEndpointsLog> logger,
        HttpContext context)
    {
        try
        {
            var validationError = await ValidateCreateProviderAsync(request, context.RequestAborted);
            if (validationError is not null)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(validationError));
            }

            var provider = new OidcProviderConfiguration
            {
                Name = request.Name,
                ProviderType = request.ProviderType,
                Authority = request.Authority,
                ClientId = request.ClientId,
                ClientSecret = request.ClientSecret,
                Enabled = request.Enabled,
            };

            var multiProviderDecision = LicenseGate.CheckEntitlement(
                context.RequestServices, FeatureCatalog.OidcMultiProviderKey);
            var created = store is PostgresOidcProviderStore sharedStore && !multiProviderDecision.IsActive
                ? await sharedStore.CreateProviderIfBelowLimitAsync(provider, 1, context.RequestAborted)
                : await store.CreateProviderAsync(provider, context.RequestAborted);
            if (created is null)
            {
                return StandardErrorHelpers.CreatePaymentRequired(
                    context, multiProviderDecision.UpgradeMessage,
                    [$"entitlement: {FeatureCatalog.OidcMultiProviderKey}"]);
            }
            var response = ToResponse(created);

            OidcProviderLog.ProviderCreated(logger, created.Name, created.ProviderId);
            return TypedResults.Created($"/api/v1/admin/oidc/providers/{created.ProviderId}",
                ApiResponse<OidcProviderResponse>.CreateSuccess(response));
        }
        catch (ConfigurationWriteConflictException)
        {
            return TypedResults.Conflict(ApiResponse<object>.Failure(ConcurrentChangeMessage));
        }
        // Intentional catch-all request-handling boundary: this is the OIDC
        // provider creation endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OidcProviderLog.CreateProviderFailed(logger, ex);
            return TypedResults.Problem(
                title: "OIDC provider creation failed",
                detail: "An internal error occurred while creating the OIDC provider.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<OidcProviderResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetProvider(
            Guid id,
            [FromServices] IOidcProviderStore store,
            [FromServices] ILogger<OidcProviderEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var provider = await store.GetProviderAsync(id, context.RequestAborted);
            if (provider == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("OIDC provider not found"));
            }

            return TypedResults.Ok(ApiResponse<OidcProviderResponse>.CreateSuccess(ToResponse(provider)));
        }
        // Intentional catch-all request-handling boundary: this is the OIDC
        // provider retrieval endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OidcProviderLog.GetProviderFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "OIDC provider retrieval failed",
                detail: "An internal error occurred while retrieving the OIDC provider.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    internal static async Task<Results<Ok<ApiResponse<OidcProviderResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateProvider(
            Guid id,
            UpdateOidcProviderRequest request,
            [FromServices] IOidcProviderStore store,
            [FromServices] ILogger<OidcProviderEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var validationError = await ValidateUpdateProviderAsync(request, context.RequestAborted);
            if (validationError is not null)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(validationError));
            }

            var result = await store.UpdateProviderAsync(id, existing => new OidcProviderConfiguration
            {
                ProviderId = existing.ProviderId,
                Name = request.Name ?? existing.Name,
                ProviderType = existing.ProviderType,
                Authority = request.Authority ?? existing.Authority,
                ClientId = request.ClientId ?? existing.ClientId,
                ClientSecret = request.ClientSecret ?? existing.ClientSecret,
                Enabled = request.Enabled ?? existing.Enabled,
                IsHealthy = existing.IsHealthy,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
                LastHealthCheck = existing.LastHealthCheck,
            }, context.RequestAborted);
            if (result is null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("OIDC provider not found"));
            }

            return TypedResults.Ok(ApiResponse<OidcProviderResponse>.CreateSuccess(ToResponse(result!)));
        }
        catch (ConfigurationWriteConflictException)
        {
            return TypedResults.Conflict(ApiResponse<object>.Failure(ConcurrentChangeMessage));
        }
        // Intentional catch-all request-handling boundary: this is the OIDC
        // provider update endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OidcProviderLog.UpdateProviderFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "OIDC provider update failed",
                detail: "An internal error occurred while updating the OIDC provider.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<object>>, NotFound<ApiResponse<object>>, Conflict<ApiResponse<object>>, ProblemHttpResult>>
        HandleDeleteProvider(
            Guid id,
            [FromServices] IOidcProviderStore store,
            [FromServices] ILogger<OidcProviderEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var deleted = await store.DeleteProviderAsync(id, context.RequestAborted);
            if (!deleted)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("OIDC provider not found"));
            }

            OidcProviderLog.ProviderDeleted(logger, id);
            return TypedResults.Ok(ApiResponse<object>.SuccessWithMessage("OIDC provider deleted"));
        }
        catch (ConfigurationWriteConflictException)
        {
            return TypedResults.Conflict(ApiResponse<object>.Failure(ConcurrentChangeMessage));
        }
        // Intentional catch-all request-handling boundary: this is the OIDC
        // provider deletion endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OidcProviderLog.DeleteProviderFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "OIDC provider deletion failed",
                detail: "An internal error occurred while deleting the OIDC provider.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<OidcProviderTestResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleTestProvider(
            Guid id,
            [FromServices] IOidcProviderStore store,
            [FromServices] ILogger<OidcProviderEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var provider = await store.GetProviderAsync(id, context.RequestAborted);
            if (provider == null)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure("OIDC provider not found"));
            }

            var testResult = await store.TestProviderAsync(id, context.RequestAborted);

            var response = new OidcProviderTestResponse
            {
                ProviderId = id,
                IsReachable = testResult.IsReachable,
                Message = testResult.Message,
                TestedAt = testResult.TestedAt,
            };

            OidcProviderLog.ProviderTested(logger, id, testResult.IsReachable);
            return TypedResults.Ok(ApiResponse<OidcProviderTestResponse>.CreateSuccess(response));
        }
        // Intentional catch-all request-handling boundary: this is the OIDC
        // provider connectivity-test endpoint; the failure is logged and mapped
        // to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OidcProviderLog.TestProviderFailed(logger, id, ex);
            return TypedResults.Problem(
                title: "OIDC provider test failed",
                detail: "An internal error occurred while testing the OIDC provider.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
