// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

// Drops a table an import left unpublished. A table no import created is refused, and one a Layer still uses
// returns 409 naming each Layer. An agent's request files a proposal a person approves (AgentApprovalRule).
internal static partial class ImportedTableDeletionEndpoints
{
    private const string ConnectionNotFound = "The requested resource was not found.";
    private const string ConnectionRefused = "The requester may not use this Connection.";
    private const string NamesRequired = "Schema and table are required.";

    internal sealed class ImportedTableDeletionEndpointsLog;

    public static void MapImportedTableDeletionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/connections/{id}/tables")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Layers")
            .RequireAdminAuthorization();

        var delete = AdminHttpOperationRouteBinding.ForConnectImport("admin.connections.tables.delete", "/connections/{id}/tables");
        group.MapMethods(delete.RoutePattern, delete.Methods, DeleteAsync)
            .WithAdminOperation(delete.Definition)
            .WithDisplayName("Delete Unpublished Imported Table")
            .Produces<ApiResponse<ImportedTableDeletionResult>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound)
            .Produces<ApiResponse<ImportedTableDeletionResult>>(StatusCodes.Status409Conflict);
    }

    internal sealed class ImportedTableRoute
    {
        [FromRoute(Name = "id")]
        public string ConnectionId { get; init; } = string.Empty;

        [FromRoute(Name = "schema")]
        public string Schema { get; init; } = string.Empty;

        [FromRoute(Name = "table")]
        public string Table { get; init; } = string.Empty;
    }

    private static async Task<IResult> DeleteAsync([AsParameters] ImportedTableRoute route, HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<ImportedTableDeletionEndpointsLog>>();
        ImportedTableDeletionResult result;
        try
        {
            var request = await CreateRequestAsync(route, context).ConfigureAwait(false);
            result = await context.RequestServices.GetRequiredService<IImportedTableDeletionService>()
                .DeleteAsync(request, context.RequestAborted).ConfigureAwait(false);
        }
        catch (ResourceNotFoundException)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure(ConnectionNotFound));
        }
        catch (ArgumentException exception)
        {
            Log.DeleteRefused(logger, exception);
            return TypedResults.BadRequest(ApiResponse<object>.Failure(NamesRequired));
        }
        catch (UnauthorizedAccessException)
        {
            return TypedResults.Forbid();
        }

        if (result.Outcome == ImportedTableDeletionOutcome.Deleted)
        {
            await RecordAuditAsync(result, context, logger).ConfigureAwait(false);
        }

        return ResultFor(result);
    }

    // Nobody is asked to approve a delete that the server would refuse now. A caller who may not administer learns nothing here.
    internal static async Task<string?> ProposalRefusalAsync(
        OperationGatewayRequest proposal, HttpContext? context, CancellationToken cancellationToken)
    {
        if (context is null
            || ApprovedOperationRequester.ReadParameters(proposal.Plan?.ExecutionPayload ?? proposal.ExecutionPayload) is not { } parameters
            || !await ApprovedOperationRequester.MayAdministerAsync(context.User, context).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var request = await CreateRequestAsync(RouteOf(parameters), context).ConfigureAwait(false);
            var refusal = await context.RequestServices.GetRequiredService<IImportedTableDeletionService>()
                .FindRefusalAsync(request, cancellationToken).ConfigureAwait(false);
            return refusal is null ? null : MessageFor(refusal);
        }
        catch (ResourceNotFoundException)
        {
            return ConnectionNotFound;
        }
        catch (ArgumentException)
        {
            return NamesRequired;
        }
        catch (UnauthorizedAccessException)
        {
            return ConnectionRefused;
        }
        catch (DbException exception)
        {
            Log.ProposalNotChecked(context.RequestServices.GetRequiredService<ILogger<ImportedTableDeletionEndpointsLog>>(), exception);
            return null;
        }
    }

    private static ImportedTableRoute RouteOf(Dictionary<string, string?> parameters) => new()
    {
        ConnectionId = parameters.GetValueOrDefault("id") ?? string.Empty,
        Schema = parameters.GetValueOrDefault("schema") ?? string.Empty,
        Table = parameters.GetValueOrDefault("table") ?? string.Empty
    };

    private static async Task<ImportedTableDeletionRequest> CreateRequestAsync(ImportedTableRoute route, HttpContext context)
    {
        var connectionId = await LayerPublishingEndpoints.ResolveConnectionIdAsync(route.ConnectionId, context).ConfigureAwait(false);
        var connectionString = await context.RequestServices.GetRequiredService<ISecureConnectionResolver>()
            .ResolveConnectionStringAsync(connectionId, context.RequestAborted).ConfigureAwait(false);
        return new ImportedTableDeletionRequest(connectionString, route.Schema, route.Table);
    }

    private static IResult ResultFor(ImportedTableDeletionResult result) => result.Outcome switch
    {
        ImportedTableDeletionOutcome.Deleted => Json(ApiResponse<ImportedTableDeletionResult>.CreateSuccess(
            result, MessageFor(result)), StatusCodes.Status200OK),
        ImportedTableDeletionOutcome.NotFound => TypedResults.NotFound(ApiResponse<object>.Failure(MessageFor(result))),
        ImportedTableDeletionOutcome.NotImported => TypedResults.BadRequest(ApiResponse<object>.Failure(MessageFor(result))),
        _ => Json(ApiResponse<ImportedTableDeletionResult>.Failure(MessageFor(result), result), StatusCodes.Status409Conflict),
    };

    private static string MessageFor(ImportedTableDeletionResult result) => result.Outcome switch
    {
        ImportedTableDeletionOutcome.Deleted => $"Table '{result.Schema}.{result.Table}' was deleted.",
        ImportedTableDeletionOutcome.NotFound => $"Table '{result.Schema}.{result.Table}' was not found.",
        ImportedTableDeletionOutcome.NotImported =>
            $"Table '{result.Schema}.{result.Table}' was not created by an import, so it is not deleted here.",
        ImportedTableDeletionOutcome.Busy =>
            $"An import or publish is using table '{result.Schema}.{result.Table}'. Try again when it finishes.",
        _ => InUseMessage(result),
    };

    private static string InUseMessage(ImportedTableDeletionResult result)
        => result.References.Count == 0
            ? result.DependentObjects.Count == 0
                ? $"Table '{result.Schema}.{result.Table}' is still used by other database objects."
                : $"Table '{result.Schema}.{result.Table}' is still used by "
                  + string.Join(", ", result.DependentObjects.Select(static name => $"view or table '{name}'")) + ". Remove those database objects first."
            : $"Table '{result.Schema}.{result.Table}' is used by "
              + string.Join(", ", result.References.Select(static layer => $"Layer '{layer.LayerName}' (id {layer.StorageLayerId})"))
              + ". Delete those Layers first.";

    private static IResult Json(ApiResponse<ImportedTableDeletionResult> response, int statusCode)
        => Results.Json(response, LayerPublishingJsonContext.Default.ApiResponseImportedTableDeletionResult, statusCode: statusCode);

    private static async Task RecordAuditAsync(
        ImportedTableDeletionResult result, HttpContext context, ILogger<ImportedTableDeletionEndpointsLog> logger)
    {
        var actor = AuditContextResolver.ResolveActor(context, out var actorType);
        var auditEvent = new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.DataDelete,
            Actor = actor,
            ActorType = actorType,
            ResourceType = "table",
            ResourceId = $"{result.Schema}.{result.Table}",
            Action = "table.delete",
            Outcome = AuditOutcome.Success,
            CorrelationId = context.TraceIdentifier,
            Details = JsonSerializer.Serialize(result, LayerPublishingJsonContext.Default.ImportedTableDeletionResult)
        };
        try
        {
            await context.RequestServices.GetRequiredService<IAuditLog>()
                .RecordAsync(auditEvent, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.AuditFailed(logger, exception);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 9671, Level = LogLevel.Warning, Message = "Imported table deletion refused")]
        public static partial void DeleteRefused(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9672, Level = LogLevel.Error, Message = "Imported table deleted but the audit record failed")]
        public static partial void AuditFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 9673, Level = LogLevel.Warning, Message = "The database did not answer whether an imported table may be deleted; the proposal is filed unchecked")]
        public static partial void ProposalNotChecked(ILogger logger, Exception exception);
    }
}
