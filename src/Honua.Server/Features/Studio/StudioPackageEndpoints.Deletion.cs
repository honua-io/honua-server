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
    private readonly record struct DeleteArtifactTarget(string KindSlug, Guid Id);

    internal static IApplicationBuilder UseStudioArtifactDeleteRouteGuard(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(static (context, next) =>
        {
            if (IsUnmatchedStudioDeleteMethodRejection(context))
            {
                context.SetEndpoint(null);
            }

            return next(context);
        });
    }

    private static bool IsUnmatchedStudioDeleteMethodRejection(HttpContext context)
    {
        // ASP.NET Core HttpMethodMatcherPolicy creates a synthetic 405 endpoint on
        // /{kind}/{id:guid} before evaluating the :guid route constraint. Clear that
        // rejection when a two-segment /api/v{version}/studio/{kind}/{id} request does
        // not target a real route (maps/apps generate or a GUID id) so retired routes
        // such as /map-packages/generate still return 404.
        if (!string.Equals(context.GetEndpoint()?.DisplayName, "405 HTTP Method Not Supported", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments is not ["api", _, "studio", var kind, var id])
        {
            return false;
        }

        if (string.Equals(id, "generate", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(kind, "maps", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(kind, "apps", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return !Guid.TryParse(id, out _);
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
