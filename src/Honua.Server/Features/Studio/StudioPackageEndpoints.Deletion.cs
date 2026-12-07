// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Studio.Models;

namespace Honua.Server.Features.Studio;

internal static partial class StudioPackageEndpoints
{
    private const string DeleteArtifactRouteTemplate = "/{kind}/{id}";

    private static readonly string[] DeletableStudioKindSegments =
    [
        "map", "maps",
        "app", "apps",
        "dashboard", "dashboards",
        "report", "reports",
        "form", "forms",
        "query", "queries",
        "analysis", "analyses",
        "workflow", "workflows",
        "gp", "geoprocessing",
        "etl",
    ];

    private readonly record struct DeleteArtifactTarget(string KindSlug, Guid Id);

    private static void MapDeleteStudioArtifactEndpoints(IEndpointRouteBuilder group)
    {
        // Map each supported Studio artifact kind as a literal prefix rather than a
        // wildcard /{kind}/{id:guid} so retired two-segment POST routes such as
        // /map-packages/generate return 404 instead of matching a DELETE-only node with 405.
        foreach (var kindSegment in DeletableStudioKindSegments)
        {
            var segment = kindSegment;
            group.MapDelete($"/{segment}/{{id:guid}}", (Guid id, HttpContext context) =>
                    HandleDeleteStudioArtifact(segment, id, context))
                .WithDisplayName("Delete Studio Artifact")
                .WithSummary($"Deletes a saved Studio artifact via {DeleteArtifactRouteTemplate} when no other Studio artifact depends on it.")
                .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Delete }));
        }
    }

    private static async Task<IResult> HandleDeleteStudioArtifact(string kind, Guid id, HttpContext context)
    {
        var kindSlug = ParseDeletableStudioKind(kind);
        if (kindSlug is null)
        {
            return BadRequest(context, "kind must be one of: map, app, dashboard, report, form, query, analysis, workflow, gp, etl.");
        }

        var logger = context.RequestServices.GetRequiredService<ILogger<StudioPackageEndpointsMarker>>();
        var target = new DeleteArtifactTarget(kindSlug, id);
        try
        {
            return await AuthorizeAndDeleteStudioArtifactAsync(target, context).ConfigureAwait(false);
        }
        catch (CapabilityUnavailableException ex)
        {
            return CapabilityUnavailable(context, ex);
        }
        catch (InvalidOperationException ex)
        {
            return MapStudioInvalidOperationException(
                StudioOperationError(context, logger, "studio.artifact.delete"), ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            StudioEndpointsLog.EndpointFailed(logger, "studio.artifact.delete", ex);
            return ServerError(context, $"Studio {target.KindSlug} could not be deleted.");
        }
    }

    private static async Task<IResult> AuthorizeAndDeleteStudioArtifactAsync(
        DeleteArtifactTarget target,
        HttpContext context)
    {
        var services = context.RequestServices;
        var service = services.GetRequiredService<IStudioPackageLifecycleService>();
        var authorization = services.GetRequiredService<StudioEndpointAuthorization>();
        var targetType = $"studio-{target.KindSlug}";
        var targetId = target.Id.ToString("D");

        var pointers = await service.GetPointersAsync(target.Id, context.RequestAborted).ConfigureAwait(false);
        if (pointers is null)
        {
            return await NotFoundAfterAuthorizationAsync(
                authorization, context,
                StudioAuthorizationOperation.DeleteContentItem,
                targetType, targetId,
                $"Studio {target.KindSlug} was not found.").ConfigureAwait(false);
        }

        var authResult = await EnsureAuthorizedAsync(
            authorization, context,
            StudioAuthorizationOperation.DeleteContentItem, pointers.OwnerId, pointers.TenantId,
            targetType, targetId).ConfigureAwait(false);
        if (authResult is not null)
        {
            return authResult;
        }

        var deleted = await service.DeleteContentItemAsync(target.Id, context.RequestAborted).ConfigureAwait(false);
        return deleted
            ? Results.Json(
                ApiResponse<object>.SuccessWithMessage($"Studio {target.KindSlug} deleted."),
                StudioApiJsonContext.Default.ApiResponseObject)
            : NotFound(context, $"Studio {target.KindSlug} was not found.");
    }

    private static string? ParseDeletableStudioKind(string? kind)
        => kind?.Trim().ToLowerInvariant() switch
        {
            "map" or "maps" => "map",
            "app" or "apps" => "app",
            "dashboard" or "dashboards" => "dashboard",
            "report" or "reports" => "report",
            "form" or "forms" => "form",
            "query" or "queries" => "query",
            "analysis" or "analyses" => "analysis",
            "workflow" or "workflows" => "workflow",
            "gp" or "geoprocessing" => "gp",
            "etl" => "etl",
            _ => null,
        };
}
