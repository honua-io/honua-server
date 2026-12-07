// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Studio.Models;

namespace Honua.Server.Features.Studio;

internal static partial class StudioPackageEndpoints
{
    private readonly record struct DeleteArtifactTarget(StudioPackageFamily Family, string KindSlug, Guid Id);

    private static async Task<IResult> HandleDeleteStudioArtifact(string kind, Guid id, HttpContext context)
    {
        var parsedKind = ParseDeletableStudioKind(kind);
        if (parsedKind is null)
        {
            return BadRequest(context, "kind must be one of: map, app, dashboard, report, form, query, analysis, workflow, gp, etl.");
        }

        var logger = context.RequestServices.GetRequiredService<ILogger<StudioPackageEndpointsMarker>>();
        var target = new DeleteArtifactTarget(parsedKind.Value.Family, parsedKind.Value.Slug, id);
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
        if (pointers is null || pointers.Family != target.Family)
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

    private static (StudioPackageFamily Family, string Slug)? ParseDeletableStudioKind(string? kind)
        => kind?.Trim().ToLowerInvariant() switch
        {
            "map" or "maps" => (StudioPackageFamily.Map, "map"),
            "app" or "apps" => (StudioPackageFamily.App, "app"),
            "dashboard" or "dashboards" => (StudioPackageFamily.Dashboard, "dashboard"),
            "report" or "reports" => (StudioPackageFamily.Report, "report"),
            "form" or "forms" => (StudioPackageFamily.Form, "form"),
            "query" or "queries" => (StudioPackageFamily.Query, "query"),
            "analysis" or "analyses" => (StudioPackageFamily.Analysis, "analysis"),
            "workflow" or "workflows" => (StudioPackageFamily.Workflow, "workflow"),
            "gp" or "geoprocessing" => (StudioPackageFamily.Geoprocessing, "gp"),
            "etl" => (StudioPackageFamily.Etl, "etl"),
            _ => null,
        };
}
