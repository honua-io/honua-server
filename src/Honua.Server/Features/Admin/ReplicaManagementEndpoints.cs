// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Console;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

// A resolution that cannot be committed leaves the conflict pending, and a provider that cannot review conflicts returns not-supported rather than an empty list.
internal static class ReplicaManagementEndpoints
{
    private static readonly TimeSpan ReplicaStaleAfter = TimeSpan.FromDays(7);

    private const string StatusActive = "active";
    private const string StatusExpired = "expired";

    public static void MapReplicaManagementEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/services/{serviceId}/replicas")
            // GA: no capability gate. The Pro entitlement is NOT implied by admin authorization, so
            // every handler enforces it explicitly below: an ungated surface must not hand
            // Community-edition admins what the GeoServices and FieldCollection sync paths already
            // charge for.
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Replicas")
            .RequireAdminAuthorization();

        _ = group.MapGet("/", HandleListReplicas)
            .WithName("ListAdminReplicas")
            .WithSummary("List named replicas registered against a feature service")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        _ = group.MapGet("/{replicaId}", HandleGetReplica)
            .WithName("GetAdminReplica")
            .WithSummary("Get detail for a single named replica")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        _ = group.MapGet("/{replicaId}/conflicts", HandleListConflicts)
            .WithName("ListAdminReplicaConflicts")
            .WithSummary("List durable disconnected-sync conflicts for a replica")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        _ = group.MapGet("/{replicaId}/conflicts/{conflictId}", HandleGetConflict)
            .WithName("GetAdminReplicaConflict")
            .WithSummary("Get base/client/server detail for a single conflict")
            .WithDescription("Requires full administrator access, because the detail carries the feature's rows")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        _ = group.MapPost("/{replicaId}/conflicts/{conflictId}/resolve", HandleResolveConflict)
            .WithName("ResolveAdminReplicaConflict")
            .WithSummary("Apply an operator-selected resolution to a pending conflict")
            .WithDescription("Requires full administrator access, because resolving a conflict reads and commits feature rows")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));
    }

    private static async Task<IResult> HandleListReplicas(
        string serviceId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IReplicaRepository replicaRepository,
        CancellationToken cancellationToken)
    {
        var (service, serviceProblem) = await ValidateServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (service is null)
        {
            return serviceProblem!;
        }

        var records = await new ServiceReplicas(resourceValidator, service).ListAsync(
            address => replicaRepository.ListByServiceAsync(address, cancellationToken),
            static record => record.ServiceId,
            cancellationToken).ConfigureAwait(false);

        var response = new ReplicaManagementListResponse
        {
            ServiceId = serviceId,
            Replicas = records.Select(ToSummary).ToArray(),
        };

        return Results.Json(
            ApiResponse<ReplicaManagementListResponse>.CreateSuccess(response),
            ReplicaManagementJsonContext.Default.ApiResponseReplicaManagementListResponse);
    }

    private static async Task<IResult> HandleGetReplica(
        string serviceId,
        string replicaId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IReplicaRepository replicaRepository,
        CancellationToken cancellationToken)
    {
        var (service, serviceProblem) = await ValidateServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (service is null)
        {
            return serviceProblem!;
        }

        var record = await replicaRepository.GetAsync(replicaId, cancellationToken).ConfigureAwait(false);
        if (record is null ||
            !await new ServiceReplicas(resourceValidator, service).IncludeAsync(record.Value.ServiceId, cancellationToken).ConfigureAwait(false))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                $"Replica '{replicaId}' not found for service '{serviceId}'.");
        }

        var detail = ToDetail(record.Value);
        return Results.Json(
            ApiResponse<ReplicaManagementDetail>.CreateSuccess(detail),
            ReplicaManagementJsonContext.Default.ApiResponseReplicaManagementDetail);
    }

    private static IResult? RequireOfflineSyncEntitlement(HttpContext context)
        => LicenseGate.RequireEntitlement(
            context,
            FeatureCatalog.FieldOpsOfflineSyncKey,
            "Offline/disconnected sync");

    private static async Task<(MetadataV2Service? Service, IResult? Problem)> ValidateServiceAsync(
        string serviceId,
        HttpContext context,
        IResourceValidator resourceValidator,
        CancellationToken cancellationToken)
    {
        var entitlement = RequireOfflineSyncEntitlement(context);
        if (entitlement != null)
        {
            return (null, entitlement);
        }

        var serviceResult = await ServiceReplicas.ResolveServiceAsync(resourceValidator, serviceId, cancellationToken)
            .ConfigureAwait(false);
        if (!serviceResult.IsValid || serviceResult.Resource == null)
        {
            var statusCode = serviceResult.ErrorCode == ResourceValidationError.InvalidIdentifier
                ? StatusCodes.Status400BadRequest
                : StatusCodes.Status404NotFound;
            var message = serviceResult.ErrorMessage ?? $"Service '{serviceId}' not found.";
            return (null, ProblemDetailsHelpers.CreateAdminProblem(context, statusCode, message));
        }

        if (!OperationTenantAuthorization.HasCrossTenantAccess(context) &&
            !TenantScopeHelpers.IsTenantVisible(context, resource: null, serviceResult.Resource))
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                $"Service '{serviceId}' not found."));
        }

        return (serviceResult.Resource, null);
    }

    private static ReplicaManagementSummary ToSummary(ReplicaRecord record) => new()
    {
        ReplicaId = record.ReplicaId,
        ReplicaName = record.ReplicaName,
        ServiceId = record.ServiceId,
        SyncModel = record.SyncModel,
        LayerIds = record.LayerIds,
        CreatedAt = record.CreatedAt,
        LastSyncTime = record.LastSyncTime,
        Status = DeriveStatus(record.LastSyncTime),
    };

    private static ReplicaManagementDetail ToDetail(ReplicaRecord record) => new()
    {
        ReplicaId = record.ReplicaId,
        ReplicaName = record.ReplicaName,
        ServiceId = record.ServiceId,
        SyncModel = record.SyncModel,
        LayerIds = record.LayerIds,
        CreatedAt = record.CreatedAt,
        LastSyncTime = record.LastSyncTime,
        LastSyncGeneration = record.LastSyncGeneration,
        Status = DeriveStatus(record.LastSyncTime),
    };

    private static string DeriveStatus(DateTimeOffset lastSyncTime) =>
        DateTimeOffset.UtcNow - lastSyncTime > ReplicaStaleAfter ? StatusExpired : StatusActive;

    // ---- Conflict review -----------------------------------------------------------------

    private static async Task<IResult> HandleListConflicts(
        string serviceId,
        string replicaId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IReplicaRepository replicaRepository,
        [FromServices] IReplicaConflictRepository conflictRepository,
        CancellationToken cancellationToken)
    {
        var (replica, problem) = await ResolveReplicaAsync(
            serviceId, replicaId, context, resourceValidator, replicaRepository, conflictRepository, cancellationToken)
            .ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        ReplicaConflictStatus? statusFilter = null;
        var statusQuery = context.Request.Query["status"].ToString();
        if (!string.IsNullOrWhiteSpace(statusQuery))
        {
            if (!TryParseStatus(statusQuery, out var parsedStatus))
            {
                return ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status400BadRequest,
                    $"Unknown conflict status filter '{statusQuery}'. Expected one of: pending, resolved, deferred.");
            }

            statusFilter = parsedStatus;
        }

        var conflicts = await conflictRepository
            .ListByReplicaAsync(replica.ReplicaId, statusFilter, cancellationToken)
            .ConfigureAwait(false);

        var response = new ReplicaConflictListResponse
        {
            ServiceId = serviceId,
            ReplicaId = replica.ReplicaId,
            StatusFilter = statusFilter is null ? null : StatusToString(statusFilter.Value),
            Conflicts = conflicts.Select(ToConflictSummary).ToArray(),
        };

        return Results.Json(
            ApiResponse<ReplicaConflictListResponse>.CreateSuccess(response),
            ReplicaManagementJsonContext.Default.ApiResponseReplicaConflictListResponse);
    }

    private static async Task<IResult> HandleGetConflict(
        string serviceId,
        string replicaId,
        string conflictId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IReplicaRepository replicaRepository,
        [FromServices] IReplicaConflictRepository conflictRepository,
        CancellationToken cancellationToken)
    {
        if (AdminDataReadAuthority.RequireEveryLayer(context) is { } refused)
        {
            return refused;
        }

        var (replica, problem) = await ResolveReplicaAsync(
            serviceId, replicaId, context, resourceValidator, replicaRepository, conflictRepository, cancellationToken)
            .ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        var conflict = await conflictRepository.GetAsync(conflictId, cancellationToken).ConfigureAwait(false);
        if (conflict is null ||
            !string.Equals(conflict.Value.ReplicaId, replica.ReplicaId, StringComparison.OrdinalIgnoreCase))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                $"Conflict '{conflictId}' not found for replica '{replicaId}'.");
        }

        return Results.Json(
            ApiResponse<ReplicaConflictDetail>.CreateSuccess(ToConflictDetail(conflict.Value)),
            ReplicaManagementJsonContext.Default.ApiResponseReplicaConflictDetail);
    }

    private static async Task<IResult> HandleResolveConflict(
        string serviceId,
        string replicaId,
        string conflictId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IReplicaRepository replicaRepository,
        [FromServices] IReplicaConflictRepository conflictRepository,
        [FromServices] ReplicaConflictResolutionService resolutionService,
        CancellationToken cancellationToken)
    {
        if (AdminDataReadAuthority.RequireEveryLayer(context) is { } refused)
        {
            return refused;
        }

        var (replica, problem) = await ResolveReplicaAsync(
            serviceId, replicaId, context, resourceValidator, replicaRepository, conflictRepository, cancellationToken)
            .ConfigureAwait(false);
        if (problem != null)
        {
            return problem;
        }

        ReplicaConflictResolutionRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync(
                    ReplicaManagementJsonContext.Default.ReplicaConflictResolutionRequest,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "Invalid conflict resolution request body.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Action) ||
            !TryParseAction(request.Action, out var action))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "A valid 'action' is required: acceptClient, keepServer, mergeFields, chooseGeometry, rejectClient, or defer.");
        }

        // The resolution is planned and committed by the shared service: it writes the resolved feature
        // state through the shared edit pipeline before recording the durable resolution, so the
        // recorded outcome always matches the committed state.
        var result = await resolutionService.ResolveAsync(
            new ReplicaConflictResolutionServiceRequest(
                replica.ReplicaId,
                conflictId,
                action,
                ActionToString(action),
                new ReplicaConflictResolutionInputs(request.FieldValues, request.Geometry),
                ConsolePrincipal.ResolveActorId(context.User) ?? "system",
                context.TraceIdentifier),
            cancellationToken)
            .ConfigureAwait(false);

        if (result.Status != ReplicaConflictResolutionStatus.Applied || result.Record is not { } resolved)
        {
            return CreateResolutionProblem(context, result, replicaId, conflictId);
        }

        var response = new ReplicaConflictResolutionResponse
        {
            Conflict = ToConflictDetail(resolved),
            CommittedNewServerState = result.CommittedNewServerState,
            Effect = EffectToString(result.Effect),
        };

        return Results.Json(
            ApiResponse<ReplicaConflictResolutionResponse>.CreateSuccess(response),
            ReplicaManagementJsonContext.Default.ApiResponseReplicaConflictResolutionResponse);
    }

    // Malformed input is 400, an inapplicable action is 409, an uncommittable resolution is 501, an indeterminate commit is 503 and stays claimed, and a failed commit is 502 and stays pending.
    private static IResult CreateResolutionProblem(
        HttpContext context,
        ReplicaConflictResolutionResult result,
        string replicaId,
        string conflictId)
    {
        var (statusCode, message) = result.Status switch
        {
            ReplicaConflictResolutionStatus.NotFound => (
                StatusCodes.Status404NotFound,
                $"Conflict '{conflictId}' not found for replica '{replicaId}'."),
            ReplicaConflictResolutionStatus.AlreadyResolved => (
                StatusCodes.Status409Conflict,
                $"Conflict '{conflictId}' has already been resolved."),
            ReplicaConflictResolutionStatus.InvalidRequest => (
                StatusCodes.Status400BadRequest,
                result.Message ?? "The conflict resolution request is not valid for the selected action."),
            ReplicaConflictResolutionStatus.NotApplicable => (
                StatusCodes.Status409Conflict,
                result.Message ?? "The selected resolution does not apply to this conflict."),
            ReplicaConflictResolutionStatus.DetectionInFlight => (
                StatusCodes.Status409Conflict,
                result.Message ?? "This conflict is still being recorded; retry the resolution shortly."),
            ReplicaConflictResolutionStatus.Stale => (
                StatusCodes.Status409Conflict,
                result.Message ?? "The feature was edited after this conflict was recorded; re-review the conflict against the current server state."),
            ReplicaConflictResolutionStatus.WriteUnsupported => (
                StatusCodes.Status501NotImplemented,
                result.Message ?? "Applying this resolution is not supported by this deployment."),
            // 503 rather than 502: the write may have landed, the resolution stays claimed, and
            // retrying the same request is the documented way to finish it.
            ReplicaConflictResolutionStatus.WriteOutcomeUnknown => (
                StatusCodes.Status503ServiceUnavailable,
                result.Message ?? "The resolved conflict state may or may not have been committed; retry the same request to complete it."),
            _ => (
                StatusCodes.Status502BadGateway,
                result.Message ?? "The resolved conflict state could not be committed; the conflict remains pending."),
        };

        return ProblemDetailsHelpers.CreateAdminProblem(context, statusCode, message);
    }

    private static async Task<(ReplicaRecord Replica, IResult? Problem)> ResolveReplicaAsync(
        string serviceId,
        string replicaId,
        HttpContext context,
        IResourceValidator resourceValidator,
        IReplicaRepository replicaRepository,
        IReplicaConflictRepository conflictRepository,
        CancellationToken cancellationToken)
    {
        var (service, serviceProblem) = await ValidateServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (service is null)
        {
            return (default, serviceProblem);
        }

        if (!conflictRepository.SupportsConflictReview)
        {
            return (default, ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status501NotImplemented,
                "Conflict review is not supported for this service's data provider."));
        }

        var record = await replicaRepository.GetAsync(replicaId, cancellationToken).ConfigureAwait(false);
        if (record is null ||
            !await new ServiceReplicas(resourceValidator, service).IncludeAsync(record.Value.ServiceId, cancellationToken).ConfigureAwait(false))
        {
            return (default, ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                $"Replica '{replicaId}' not found for service '{serviceId}'."));
        }

        return (record.Value, null);
    }

    private static ReplicaConflictSummary ToConflictSummary(ReplicaConflictRecord record) => new()
    {
        ConflictId = record.ConflictId,
        ReplicaId = record.ReplicaId,
        ServiceId = record.ServiceId,
        LayerId = record.LayerId,
        ObjectId = record.ObjectId,
        ConflictType = ConflictTypeToString(record.ConflictType),
        Status = StatusToString(record.Status),
        ServerGeneration = record.ServerGeneration,
        ClientEditApplied = record.ClientEditApplied,
        ClientEditOutcomeUnknown = record.ClientEditOutcomeUnknown,
        ClientEditSuperseded = record.ClientEditSuperseded,
        DetectedAt = record.DetectedAt,
    };

    private static ReplicaConflictDetail ToConflictDetail(ReplicaConflictRecord record)
    {
        var baseState = ParseStateJson(record.BaseStateJson);
        var clientState = ParseStateJson(record.ClientStateJson);
        var serverState = ParseStateJson(record.ServerStateJson);
        var (geometryChanged, fieldChanges) = ReplicaConflictDiff.Compute(baseState, clientState, serverState);

        return new ReplicaConflictDetail
        {
            ConflictId = record.ConflictId,
            ReplicaId = record.ReplicaId,
            ServiceId = record.ServiceId,
            LayerId = record.LayerId,
            ObjectId = record.ObjectId,
            ConflictType = ConflictTypeToString(record.ConflictType),
            Status = StatusToString(record.Status),
            SyncOperationId = record.SyncOperationId,
            DeviceId = record.DeviceId,
            UserId = record.UserId,
            ServerGeneration = record.ServerGeneration,
            ClientEditApplied = record.ClientEditApplied,
            ClientEditOutcomeUnknown = record.ClientEditOutcomeUnknown,
            ClientEditSuperseded = record.ClientEditSuperseded,
            BaseState = baseState,
            ClientState = clientState,
            ServerState = serverState,
            GeometryChanged = geometryChanged,
            FieldChanges = fieldChanges.Length > 0 ? fieldChanges : null,
            DetectedAt = record.DetectedAt,
            ResolutionAction = record.ResolutionAction is null ? null : ActionToString(record.ResolutionAction.Value),
            ResolvedBy = record.ResolvedBy,
            ResolvedAt = record.ResolvedAt,
            ResolvedServerGeneration = record.ResolvedServerGeneration,
        };
    }

    private static JsonElement? ParseStateJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Stored state is opaque; if it is not valid JSON, omit it rather than failing the read.
            return null;
        }
    }

    private static bool TryParseStatus(string value, out ReplicaConflictStatus status)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "pending":
                status = ReplicaConflictStatus.Pending;
                return true;
            case "resolved":
                status = ReplicaConflictStatus.Resolved;
                return true;
            case "deferred":
                status = ReplicaConflictStatus.Deferred;
                return true;
            default:
                status = default;
                return false;
        }
    }

    private static bool TryParseAction(string value, out ReplicaConflictResolutionAction action)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "acceptclient":
                action = ReplicaConflictResolutionAction.AcceptClient;
                return true;
            case "keepserver":
                action = ReplicaConflictResolutionAction.KeepServer;
                return true;
            case "mergefields":
                action = ReplicaConflictResolutionAction.MergeFields;
                return true;
            case "choosegeometry":
                action = ReplicaConflictResolutionAction.ChooseGeometry;
                return true;
            case "rejectclient":
                action = ReplicaConflictResolutionAction.RejectClient;
                return true;
            case "defer":
                action = ReplicaConflictResolutionAction.Defer;
                return true;
            default:
                action = default;
                return false;
        }
    }

    private static string ConflictTypeToString(ReplicaConflictType type) => type switch
    {
        ReplicaConflictType.Attribute => "attribute",
        ReplicaConflictType.Geometry => "geometry",
        ReplicaConflictType.DeleteUpdate => "deleteUpdate",
        ReplicaConflictType.UpdateDelete => "updateDelete",
        ReplicaConflictType.DuplicateInsert => "duplicateInsert",
        ReplicaConflictType.Attachment => "attachment",
        ReplicaConflictType.Relationship => "relationship",
        ReplicaConflictType.DeleteDelete => "deleteDelete",
        _ => type.ToString().ToLowerInvariant(),
    };

    private static string StatusToString(ReplicaConflictStatus status) => status switch
    {
        ReplicaConflictStatus.Pending => "pending",
        ReplicaConflictStatus.Resolved => "resolved",
        ReplicaConflictStatus.Deferred => "deferred",
        _ => status.ToString().ToLowerInvariant(),
    };

    private static string EffectToString(ReplicaConflictResolutionEffect effect) => effect switch
    {
        ReplicaConflictResolutionEffect.None => "none",
        ReplicaConflictResolutionEffect.WriteFeatureState => "writeFeatureState",
        ReplicaConflictResolutionEffect.DeleteFeature => "deleteFeature",
        _ => effect.ToString().ToLowerInvariant(),
    };

    private static string ActionToString(ReplicaConflictResolutionAction action) => action switch
    {
        ReplicaConflictResolutionAction.AcceptClient => "acceptClient",
        ReplicaConflictResolutionAction.KeepServer => "keepServer",
        ReplicaConflictResolutionAction.MergeFields => "mergeFields",
        ReplicaConflictResolutionAction.ChooseGeometry => "chooseGeometry",
        ReplicaConflictResolutionAction.RejectClient => "rejectClient",
        ReplicaConflictResolutionAction.Defer => "defer",
        _ => action.ToString(),
    };
}
