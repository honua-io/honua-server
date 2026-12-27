// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Console.Publications;

internal static class ContentPublicationEndpoints
{
    private const int MaxVersionsPageSize = 100;

    internal sealed class ContentPublicationManagementLog;

    public static void MapContentPublicationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/console/publications")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Console", "Publications")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapPost("/", HandlePublish)
            .WithDisplayName("Publish Content Artifact")
            .WithSummary("Publishes a new immutable artifact version and claims a server-owned route.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);

        group.MapGet("/", HandleList)
            .WithDisplayName("List Content Publications")
            .WithSummary("Lists publications with cursor paging. Optional lifecycle filter. An empty registry returns an empty page.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/{publicationId}", HandleGet)
            .WithDisplayName("Get Content Publication")
            .WithSummary("Returns the server-owned route state plus the publication's immutable versions.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/{publicationId}/versions/{versionSelector}", HandleGetVersion)
            .WithDisplayName("Get Content Publication Version")
            .WithSummary("Returns one immutable version by revision number, 'v{n}', or version id.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/{publicationId}/versions/{versionSelector}/document", HandleGetVersionDocument)
            .WithDisplayName("Get Content Publication Version Document")
            .WithSummary("Returns the stored document, content hash, and publication concurrency token for one immutable version.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapPost("/{publicationId}/republish", HandleRepublish)
            .WithDisplayName("Republish Content Artifact")
            .WithSummary("Creates a new immutable version and moves the active route pointer to it.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);

        group.MapPost("/{publicationId}/rollback", HandleRollback)
            .WithDisplayName("Roll Back Content Route")
            .WithSummary("Moves the active route pointer to an earlier immutable version and records the rollback pointer.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);

        group.MapPatch("/{publicationId}/policy", HandleUpdatePolicy)
            .WithDisplayName("Update Content Publication Policy")
            .WithSummary("Updates server-owned visibility/share/embed/public-link policy and records an audited event.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Patch }))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants);
    }

    private static async Task<IResult> HandlePublish(
        [FromBody] PublishContentRequest? request,
        [FromServices] IContentPublicationService service,
        [FromServices] IAuditLog auditLog,
        [FromServices] ILogger<ContentPublicationManagementLog> logger,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.Publish);
        try
        {
            if (request is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, "Request body is required.");
            }

            var actor = ConsolePrincipal.ResolveActorId(context.User) ?? "system";
            var detail = await service.PublishAsync(request, actor, context.TraceIdentifier, context.RequestAborted).ConfigureAwait(false);

            activity?.SetTag(ContentPublicationTelemetry.TagPublicationId, detail.Route.PublicationId);
            activity?.SetTag(ContentPublicationTelemetry.TagRouteSlug, detail.Route.RouteSlug);
            activity?.SetTag(ContentPublicationTelemetry.TagKind, detail.Route.Kind.ToString());

            await ContentPublicationAudit.RecordAsync(auditLog, context, "content-publication.publish", AuditOutcome.Success, detail.Route.PublicationId).ConfigureAwait(false);
            ContentPublicationEndpointsLog.Published(logger, detail.Route.PublicationId, detail.Route.RouteSlug);
            return Results.Json(ContentPublicationLinks.ForCaller(context, detail), ContentPublicationJsonContext.Default.ContentPublicationDetail, statusCode: StatusCodes.Status201Created);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content publish endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "publications.publish", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "An internal error occurred while publishing content.");
        }
    }

    private static async Task<IResult> HandleList(
        [FromServices] IContentPublicationService service,
        [FromServices] ILogger<ContentPublicationManagementLog> logger,
        HttpContext context,
        [FromQuery] string? cursor = null,
        [FromQuery] int limit = 25,
        [FromQuery] string? lifecycle = null)
    {
        try
        {
            if (!TryParseLifecycleFilter(lifecycle, out var lifecycleFilter, out var lifecycleError))
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, lifecycleError);
            }

            var page = await service.ListAsync(
                new ContentPublicationListQuery
                {
                    Cursor = cursor,
                    Limit = limit,
                    Lifecycle = lifecycleFilter,
                },
                context.RequestAborted).ConfigureAwait(false);

            ContentPublicationEndpointsLog.Listed(logger, page.Items.Count, page.Total);
            return Results.Json(ContentPublicationLinks.ForCaller(context, page), ContentPublicationJsonContext.Default.ContentPublicationListResponse);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content publication list endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "publications.list", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "An internal error occurred while listing content publications.");
        }
    }

    private static bool TryParseLifecycleFilter(string? lifecycle, out ContentPublicationLifecycle? parsed, out string error)
    {
        parsed = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(lifecycle))
        {
            return true;
        }

        if (!Enum.TryParse<ContentPublicationLifecycle>(lifecycle.Trim(), ignoreCase: true, out var value)
            || !Enum.IsDefined(value))
        {
            error = "lifecycle must be active, suspended, or archived.";
            return false;
        }

        parsed = value;
        return true;
    }

    private static async Task<IResult> HandleGet(
        string publicationId,
        [FromServices] IContentPublicationService service,
        [FromServices] ILogger<ContentPublicationManagementLog> logger,
        HttpContext context)
    {
        try
        {
            var detail = await service.GetAsync(publicationId, context.RequestAborted).ConfigureAwait(false);
            return detail is null
                ? ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "Content publication not found.")
                : Results.Json(ContentPublicationLinks.ForCaller(context, detail), ContentPublicationJsonContext.Default.ContentPublicationDetail);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content publication get endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "publications.get", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "An internal error occurred while retrieving the content publication.");
        }
    }

    private static async Task<IResult> HandleGetVersion(
        string publicationId,
        string versionSelector,
        [FromServices] IContentPublicationService service,
        [FromServices] ILogger<ContentPublicationManagementLog> logger,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.RevisionPreview);
        try
        {
            var resolved = await service.GetVersionAsync(publicationId, versionSelector, context.RequestAborted).ConfigureAwait(false);
            if (resolved is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "Content publication version not found.");
            }

            activity?.SetTag(ContentPublicationTelemetry.TagPublicationId, publicationId);
            activity?.SetTag(ContentPublicationTelemetry.TagRevision, resolved.Revision);
            return Results.Json(ContentPublicationLinks.ForCaller(context, resolved), ContentPublicationJsonContext.Default.ContentPublicationVersion);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the publication version get endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "publications.version", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "An internal error occurred while retrieving the version.");
        }
    }

    internal sealed class VersionDocumentRequest
    {
        public required string PublicationId { get; init; }

        public required string VersionSelector { get; init; }

        [FromServices]
        public required IContentPublicationService Service { get; init; }

        [FromServices]
        public required ILogger<ContentPublicationManagementLog> Logger { get; init; }

        public required HttpContext Context { get; init; }
    }

    private static async Task<IResult> HandleGetVersionDocument([AsParameters] VersionDocumentRequest request)
    {
        using var activity = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.RevisionPreview);
        try
        {
            var (route, resolved, error) = await ResolveAuthorizedVersionAsync(request).ConfigureAwait(false);
            if (error is not null || route is null || resolved is null)
            {
                return error!;
            }

            activity?.SetTag(ContentPublicationTelemetry.TagPublicationId, request.PublicationId);
            activity?.SetTag(ContentPublicationTelemetry.TagRevision, resolved.Revision);
            request.Context.Response.Headers.ETag = $"\"{route.Etag}\"";
            return Results.Json(BuildVersionDocument(resolved, route), ContentPublicationJsonContext.Default.ContentPublicationVersionDocument);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(request.Context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(request.Logger, "publications.version.document", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(request.Context, StatusCodes.Status500InternalServerError, "An internal error occurred while retrieving the version document.");
        }
    }

    private static async Task<(ContentPublicationRouteState? Route, ContentPublicationVersion? Version, IResult? Error)>
        ResolveAuthorizedVersionAsync(VersionDocumentRequest request)
    {
        var resolved = await request.Service.GetVersionAsync(request.PublicationId, request.VersionSelector, request.Context.RequestAborted).ConfigureAwait(false);
        if (resolved is null)
        {
            return (null, null, ProblemDetailsHelpers.CreateAdminProblem(request.Context, StatusCodes.Status404NotFound, "Content publication version not found."));
        }

        var detail = await request.Service.GetAsync(request.PublicationId, request.Context.RequestAborted).ConfigureAwait(false);
        if (detail is null)
        {
            return (null, null, ProblemDetailsHelpers.CreateAdminProblem(request.Context, StatusCodes.Status404NotFound, "Content publication not found."));
        }

        return CanReadVersionDocument(request.Context, detail.Route, resolved)
            ? (detail.Route, resolved, null)
            : (null, null, AdminDataReadAuthority.RequireEveryLayer(request.Context)!);
    }

    private static bool CanReadVersionDocument(
        HttpContext context,
        ContentPublicationRouteState route,
        ContentPublicationVersion resolved)
        => AdminDataReadAuthority.CoversEveryLayer(context)
            || (route.Policy.Visibility == ContentPublicationVisibility.Public
                && string.Equals(resolved.VersionId, route.ActiveVersionId, StringComparison.Ordinal));

    private static ContentPublicationVersionDocument BuildVersionDocument(
        ContentPublicationVersion resolved,
        ContentPublicationRouteState route) => new()
        {
            PublicationId = resolved.PublicationId,
            VersionId = resolved.VersionId,
            Revision = resolved.Revision,
            Kind = resolved.Kind,
            RouteSlug = resolved.RouteSlug,
            Title = resolved.Title,
            ContentHash = resolved.ContentHash,
            ContentPayload = resolved.ContentPayload,
            Etag = route.Etag,
            Generation = route.Generation,
            DefaultViewBbox = resolved.DefaultViewBbox,
            Dependencies = resolved.Dependencies,
            CreatedBy = resolved.CreatedBy,
            CreatedAt = resolved.CreatedAt,
        };

    private static async Task<IResult> HandleRepublish(
        string publicationId,
        [FromBody] RepublishContentRequest? request,
        [FromServices] IContentPublicationService service,
        [FromServices] IAuditLog auditLog,
        [FromServices] ILogger<ContentPublicationManagementLog> logger,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.Republish);
        try
        {
            if (request is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, "Request body is required.");
            }

            var actor = ConsolePrincipal.ResolveActorId(context.User) ?? "system";
            var detail = await service.RepublishAsync(publicationId, request, actor, context.TraceIdentifier, context.RequestAborted).ConfigureAwait(false);

            activity?.SetTag(ContentPublicationTelemetry.TagPublicationId, publicationId);
            activity?.SetTag(ContentPublicationTelemetry.TagRevision, detail.Route.ActiveRevision);
            await ContentPublicationAudit.RecordAsync(auditLog, context, "content-publication.republish", AuditOutcome.Success, publicationId).ConfigureAwait(false);
            ContentPublicationEndpointsLog.Republished(logger, publicationId, detail.Route.RouteSlug, detail.Route.ActiveRevision);
            return Results.Json(ContentPublicationLinks.ForCaller(context, detail), ContentPublicationJsonContext.Default.ContentPublicationDetail);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content republish endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "publications.republish", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "An internal error occurred while republishing content.");
        }
    }

    private static async Task<IResult> HandleRollback(
        string publicationId,
        [FromBody] RollbackContentRequest? request,
        [FromServices] IContentPublicationService service,
        [FromServices] IAuditLog auditLog,
        [FromServices] ILogger<ContentPublicationManagementLog> logger,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.Rollback);
        try
        {
            if (request is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, "Request body is required.");
            }

            var actor = ConsolePrincipal.ResolveActorId(context.User) ?? "system";
            var detail = await service.RollbackAsync(publicationId, request, actor, context.TraceIdentifier, context.RequestAborted).ConfigureAwait(false);

            activity?.SetTag(ContentPublicationTelemetry.TagPublicationId, publicationId);
            activity?.SetTag(ContentPublicationTelemetry.TagRevision, detail.Route.ActiveRevision);
            await ContentPublicationAudit.RecordAsync(auditLog, context, "content-publication.rollback", AuditOutcome.Success, publicationId).ConfigureAwait(false);
            ContentPublicationEndpointsLog.RolledBack(logger, publicationId, detail.Route.RouteSlug, detail.Route.ActiveRevision);
            return Results.Json(ContentPublicationLinks.ForCaller(context, detail), ContentPublicationJsonContext.Default.ContentPublicationDetail);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the content rollback endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "publications.rollback", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "An internal error occurred while rolling back content.");
        }
    }

    private static async Task<IResult> HandleUpdatePolicy(
        string publicationId,
        [FromBody] UpdatePublicationPolicyRequest? request,
        [FromServices] IContentPublicationService service,
        [FromServices] IAuditLog auditLog,
        [FromServices] ILogger<ContentPublicationManagementLog> logger,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.PolicyUpdate);
        try
        {
            if (request is null)
            {
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, "Request body is required.");
            }

            var actor = ConsolePrincipal.ResolveActorId(context.User) ?? "system";
            var result = await service.UpdatePolicyAsync(publicationId, request, actor, context.TraceIdentifier, context.RequestAborted).ConfigureAwait(false);

            activity?.SetTag(ContentPublicationTelemetry.TagPublicationId, publicationId);
            await ContentPublicationAudit.RecordAsync(
                auditLog,
                context,
                "content-publication.policy.update",
                AuditOutcome.Success,
                publicationId,
                eventType: AuditEventType.ConfigChange).ConfigureAwait(false);
            ContentPublicationEndpointsLog.PolicyUpdated(logger, publicationId, result.Detail.Route.RouteSlug);

            var response = new ContentPublicationPolicyUpdateResponse
            {
                Route = ContentPublicationLinks.ForCaller(context, result.Detail.Route),
                CreatedPublicLinkId = result.CreatedPublicLinkId,
                CreatedPublicLinkToken = result.CreatedPublicLinkToken,
            };
            return Results.Json(response, ContentPublicationJsonContext.Default.ContentPublicationPolicyUpdateResponse);
        }
        catch (ContentPublicationException ex)
        {
            return ToProblem(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all request-handling boundary: logs and returns a generic
        // 500 problem response for the publication policy update endpoint.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "publications.policy", ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError, "An internal error occurred while updating the policy.");
        }
    }

    // Validation failures carry field-addressable errors so the console can bind them onto report and dashboard inputs.
    private static IResult ToProblem(HttpContext context, ContentPublicationException exception)
        => exception is ContentPublicationValidationException validation
            ? ProblemDetailsHelpers.CreateValidationProblem(context, validation.StatusCode, validation.Errors, validation.Message)
            : ProblemDetailsHelpers.CreateAdminProblem(context, exception.StatusCode, exception.Message);
}
