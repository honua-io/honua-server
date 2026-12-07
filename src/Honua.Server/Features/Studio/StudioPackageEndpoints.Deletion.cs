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
    private static async Task<IResult> HandleDeleteContentItem(Guid itemId, HttpContext context)
    {
        var services = context.RequestServices;
        var service = services.GetRequiredService<IStudioPackageLifecycleService>();
        var authorization = services.GetRequiredService<StudioEndpointAuthorization>();
        var logger = services.GetRequiredService<ILogger<StudioPackageEndpointsMarker>>();
        try
        {
            var pointers = await service.GetPointersAsync(itemId, context.RequestAborted).ConfigureAwait(false);
            if (pointers is null)
            {
                return await NotFoundAfterAuthorizationAsync(
                    authorization, context,
                    StudioAuthorizationOperation.DeleteContentItem,
                    resourceType: "studio-content-item", resourceId: itemId.ToString("D"),
                    "Studio content item was not found.").ConfigureAwait(false);
            }

            var authResult = await EnsureAuthorizedAsync(
                authorization, context,
                StudioAuthorizationOperation.DeleteContentItem, pointers.OwnerId, pointers.TenantId,
                resourceType: "studio-content-item", resourceId: itemId.ToString("D")).ConfigureAwait(false);
            if (authResult is not null)
            {
                return authResult;
            }

            var deleted = await service.DeleteContentItemAsync(itemId, context.RequestAborted).ConfigureAwait(false);
            return deleted
                ? Results.Json(
                    ApiResponse<object>.SuccessWithMessage("Studio content item deleted."),
                    StudioApiJsonContext.Default.ApiResponseObject)
                : NotFound(context, "Studio content item was not found.");
        }
        catch (CapabilityUnavailableException ex)
        {
            return CapabilityUnavailable(context, ex);
        }
        catch (InvalidOperationException ex)
        {
            return MapStudioInvalidOperationException(
                StudioOperationError(context, logger, "content-item.delete"), ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            StudioEndpointsLog.EndpointFailed(logger, "content-item.delete", ex);
            return ServerError(context, "Studio content item could not be deleted.");
        }
    }
}
