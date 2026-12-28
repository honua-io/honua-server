// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Share.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin.Share;

internal static partial class ShareAdminEndpoints
{
    private static async Task<IResult> HandleListDefinitions(
        HttpContext context,
        [FromServices] IShareExportStore store,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger,
        [FromQuery] string? serviceName = null,
        [FromQuery] string? resourceId = null,
        [FromQuery] int? serviceLayerIndex = null,
        [FromQuery] string? destinationType = null,
        [FromQuery] string? scheduleState = null,
        [FromQuery] string? cursor = null,
        [FromQuery] int? limit = null)
    {
        var (resolvedIndex, filterError) = ResolveServiceLayerIndexFilter(context, serviceLayerIndex);
        if (filterError is not null)
        {
            return BadRequest(context, filterError);
        }

        serviceLayerIndex = resolvedIndex;

        if (!TryValidateCursor(cursor, out var cursorError))
        {
            return BadRequest(context, cursorError);
        }

        if (!TryParseOptionalEnum(destinationType, out ShareExportDestinationType? destination, out var destinationError))
        {
            return BadRequest(context, destinationError);
        }

        if (!TryParseOptionalEnum(scheduleState, out ShareExportScheduleState? state, out var stateError))
        {
            return BadRequest(context, stateError);
        }

        try
        {
            var page = await store.ListDefinitionsAsync(
                    new ShareExportDefinitionQuery
                    {
                        ServiceName = NullIfWhiteSpace(serviceName),
                        ResourceId = NullIfWhiteSpace(resourceId),
                        LayerId = serviceLayerIndex,
                        DestinationType = destination,
                        ScheduleState = state,
                        Cursor = cursor,
                        Limit = ClampLimit(limit)
                    },
                    context.RequestAborted)
                .ConfigureAwait(false);

            return Results.Json(
                new ShareExportDefinitionPageResponse
                {
                    Items = page.Items.Select(MapDefinition).ToArray(),
                    NextCursor = page.NextCursor
                },
                ShareAdminJsonContext.Default.ShareExportDefinitionPageResponse);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.list", ex);
            return ServerError(context, "Share export listing failed.");
        }
    }

    private static async Task<IResult> HandleCreateDefinition(
        HttpContext context,
        ShareExportDefinitionRequest request,
        [FromServices] IShareExportStore store,
        [FromServices] IShareExportDestinationResolver destinationResolver,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
    {
        var now = timeProvider.GetUtcNow();
        if (!TryBuildDefinition(
                context,
                request,
                exportId: Guid.NewGuid().ToString("N"),
                createdAt: now,
                updatedAt: now,
                lastRunAt: null,
                nextRunAt: null,
                destinationResolver,
                out var definition,
                out var validationProblem))
        {
            return validationProblem;
        }

        try
        {
            var stored = await store.CreateDefinitionAsync(definition, context.RequestAborted).ConfigureAwait(false);
            context.Response.Headers.Location = $"/api/v1/admin/share/exports/{stored.ExportId}";
            ShareAdminLog.ExportDefinitionCreated(
                logger,
                stored.ExportId,
                stored.ServiceName,
                stored.LayerId,
                stored.DestinationStatus);
            return Results.Json(
                MapDefinition(stored),
                ShareAdminJsonContext.Default.ShareExportDefinitionResponse,
                statusCode: StatusCodes.Status201Created);
        }
        catch (ShareExportStoreConflictException ex)
        {
            return Conflict(context, ex.Message);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.create", ex);
            return ServerError(context, "Share export creation failed.");
        }
    }

    private static async Task<IResult> HandleGetDefinition(
        HttpContext context,
        string exportId,
        [FromServices] IShareExportStore store,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
    {
        try
        {
            var definition = await store.GetDefinitionAsync(exportId, context.RequestAborted).ConfigureAwait(false);
            return definition is null
                ? NotFound(context, "Share export definition was not found.")
                : Results.Json(MapDefinition(definition), ShareAdminJsonContext.Default.ShareExportDefinitionResponse);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.get", ex);
            return ServerError(context, "Share export retrieval failed.");
        }
    }

    private static async Task<IResult> HandleUpdateDefinition(
        HttpContext context,
        string exportId,
        ShareExportDefinitionRequest request,
        [FromServices] IShareExportStore store,
        [FromServices] IShareExportDestinationResolver destinationResolver,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
    {
        try
        {
            var existing = await store.GetDefinitionAsync(exportId, context.RequestAborted).ConfigureAwait(false);
            if (existing is null)
            {
                return NotFound(context, "Share export definition was not found.");
            }

            if (!TryBuildDefinition(
                    context,
                    request,
                    exportId,
                    existing.CreatedAt,
                    timeProvider.GetUtcNow(),
                    existing.LastRunAt,
                    existing.NextRunAt,
                    destinationResolver,
                    out var definition,
                    out var validationProblem))
            {
                return validationProblem;
            }

            var stored = await store.UpdateDefinitionAsync(definition, context.RequestAborted).ConfigureAwait(false);
            return stored is null
                ? NotFound(context, "Share export definition was not found.")
                : Results.Json(MapDefinition(stored), ShareAdminJsonContext.Default.ShareExportDefinitionResponse);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.update", ex);
            return ServerError(context, "Share export update failed.");
        }
    }

    private static async Task<IResult> HandleDeleteDefinition(
        HttpContext context,
        string exportId,
        [FromServices] IShareExportStore store,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
    {
        try
        {
            var deleted = await store.DeleteDefinitionAsync(exportId, context.RequestAborted).ConfigureAwait(false);
            return deleted ? Results.NoContent() : NotFound(context, "Share export definition was not found.");
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.delete", ex);
            return ServerError(context, "Share export deletion failed.");
        }
    }

    private static Task<IResult> HandlePause(
        HttpContext context,
        string exportId,
        [FromServices] IShareExportStore store,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
        => UpdateScheduleStateAsync(
            context,
            exportId,
            ShareExportScheduleState.Paused,
            store,
            timeProvider,
            logger,
            "share.exports.pause");

    private static Task<IResult> HandleResume(
        HttpContext context,
        string exportId,
        [FromServices] IShareExportStore store,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
        => UpdateScheduleStateAsync(
            context,
            exportId,
            ShareExportScheduleState.Active,
            store,
            timeProvider,
            logger,
            "share.exports.resume");

    private static async Task<IResult> HandleListRuns(
        HttpContext context,
        string exportId,
        [FromServices] IShareExportStore store,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger,
        [FromQuery] string? cursor = null,
        [FromQuery] int? limit = null)
    {
        if (!TryValidateCursor(cursor, out var cursorError))
        {
            return BadRequest(context, cursorError);
        }

        try
        {
            var definition = await store.GetDefinitionAsync(exportId, context.RequestAborted).ConfigureAwait(false);
            if (definition is null)
            {
                return NotFound(context, "Share export definition was not found.");
            }

            var page = await store.ListRunsAsync(
                    exportId,
                    cursor,
                    ClampLimit(limit),
                    context.RequestAborted)
                .ConfigureAwait(false);

            return Results.Json(
                new ShareExportRunPageResponse
                {
                    Items = page.Items.Select(MapRun).ToArray(),
                    NextCursor = page.NextCursor
                },
                ShareAdminJsonContext.Default.ShareExportRunPageResponse);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.runs.list", ex);
            return ServerError(context, "Share export run listing failed.");
        }
    }

    private static async Task<IResult> HandleGetRun(
        HttpContext context,
        string exportId,
        string runId,
        [FromServices] IShareExportStore store,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger)
    {
        try
        {
            var run = await store.GetRunAsync(exportId, runId, context.RequestAborted).ConfigureAwait(false);
            return run is null
                ? NotFound(context, "Share export run was not found.")
                : Results.Json(MapRun(run), ShareAdminJsonContext.Default.ShareExportRunResponse);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.exports.runs.get", ex);
            return ServerError(context, "Share export run retrieval failed.");
        }
    }

    private static async Task<IResult> UpdateScheduleStateAsync(
        HttpContext context,
        string exportId,
        ShareExportScheduleState scheduleState,
        IShareExportStore store,
        TimeProvider timeProvider,
        ILogger logger,
        string operation)
    {
        try
        {
            var definition = await store.GetDefinitionAsync(exportId, context.RequestAborted).ConfigureAwait(false);
            if (definition is null)
            {
                return NotFound(context, "Share export definition was not found.");
            }

            var updated = definition with
            {
                ScheduleState = scheduleState,
                UpdatedAt = timeProvider.GetUtcNow()
            };
            var stored = await store.UpdateDefinitionAsync(updated, context.RequestAborted).ConfigureAwait(false);
            return stored is null
                ? NotFound(context, "Share export definition was not found.")
                : Results.Json(MapDefinition(stored), ShareAdminJsonContext.Default.ShareExportDefinitionResponse);
        }
        catch (ShareExportStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, operation, ex);
            return ServerError(context, "Share export schedule-state update failed.");
        }
    }
}
