// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Capabilities;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.ServiceDefaults;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static void MapReplicaConflictReceiptEndpoint(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/rest/services/{serviceId}/FeatureServer/replicas/{replicaId}/conflicts/{conflictId}",
                HandleReplicaConflictReceipt)
            .WithDisplayName("Get Replica Conflict Receipt")
            .WithName("ReplicaConflictReceipt")
            .WithSummary("Get owner-scoped status receipt for a specific replica conflict")
            .WithDescription("Returns the read-only resolution status receipt for a conflict belonging to the authenticated caller's replica")
            .WithTags("FeatureServer")
            .RequireAuthorization()
            .Produces<ReplicaConflictReceiptResponse>(200, "application/json")
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .WithCapabilityGate("sync.offline");
    }

    private static async Task<IResult> HandleReplicaConflictReceipt(
        [AsParameters] ConflictReceiptRoute route,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.replicaConflictReceipt");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, route.ServiceId);
        activity?.SetTag("honua.replicaId", route.ReplicaId);

        var entitlementGate = RequireOfflineSyncEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var (owned, error) = await ResolveOwnedReplicaForReceiptAsync(
            route, context, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        return await ReadConflictReceiptAsync(owned!.Value, context, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IResult> ReadConflictReceiptAsync(
        OwnedReplicaReceiptContext owned,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var conflictRepository = context.RequestServices.GetRequiredService<IReplicaConflictRepository>();
        if (!conflictRepository.SupportsConflictReview)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "Conflict receipts are not supported for this service's data store.");
        }

        var conflict = await conflictRepository.GetAsync(owned.Route.ConflictId, cancellationToken).ConfigureAwait(false);
        if (conflict is null ||
            !string.Equals(conflict.Value.ReplicaId, owned.Replica.ReplicaId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(conflict.Value.ServiceId, owned.Route.ServiceId, StringComparison.OrdinalIgnoreCase) ||
            !owned.Layers.Any(layer => layer.PublicLayerId == conflict.Value.LayerId))
        {
            return ConflictReceiptNotFound(context, owned.Route);
        }

        context.Response.Headers.CacheControl = "no-store";
        var response = BuildConflictReceiptResponse(conflict.Value);
        return Results.Json(response, FeatureServerJsonContext.Default.ReplicaConflictReceiptResponse, contentType: "application/json");
    }

    private static async Task<(OwnedReplicaReceiptContext? Owned, IResult? Error)> ResolveOwnedReplicaForReceiptAsync(
        ConflictReceiptRoute route,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var (service, snapshot, principalId, validationError) = await ValidateReceiptContextAsync(
            route.ServiceId, context, cancellationToken).ConfigureAwait(false);
        if (validationError is not null)
        {
            return (null, validationError);
        }

        var replicaRepository = context.RequestServices.GetRequiredService<IReplicaRepository>();
        var record = await replicaRepository.GetAsync(route.ReplicaId, cancellationToken).ConfigureAwait(false);
        if (record is null ||
            !string.Equals(record.Value.ServiceId, route.ServiceId, StringComparison.OrdinalIgnoreCase) ||
            !ReplicaSecurity.IsOwner(record.Value.OwnerId, principalId))
        {
            return (null, ConflictReceiptNotFound(context, route));
        }

        var replicaRecord = record.Value;
        var replicaAccess = await ResolveReplicaLayerAccessAsync(
            context, service!, snapshot!, AccessScope.Read, cancellationToken).ConfigureAwait(false);
        if (!TryResolveReplicaLayersV2(context, service!, snapshot!, ToReplicaState(replicaRecord), replicaAccess, out var replicaLayers, out var replicaLayerError))
        {
            return (null, replicaLayerError ?? ConflictReceiptNotFound(context, route));
        }

        var syncCapabilityError = RequireServiceSyncCapability(context, service!);
        return syncCapabilityError is not null
            ? (null, syncCapabilityError)
            : (new OwnedReplicaReceiptContext(route, replicaRecord, replicaLayers), null);
    }

    private static async Task<(MetadataV2Service? Service, MetadataV2GraphSnapshot? Snapshot, string? PrincipalId, IResult? Error)> ValidateReceiptContextAsync(
        string serviceId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var serviceValidationResult = await ValidateReplicationServiceV2Async(serviceId, context, cancellationToken);
        if (serviceValidationResult.ErrorResult is not null)
        {
            return (null, null, null, serviceValidationResult.ErrorResult);
        }

        if (!TryValidateOutputFormat(context.Request.Query["f"], JsonOnlyFormats, out _, out var formatError))
        {
            return (null, null, null, StandardErrorHelpers.CreateBadRequest(context, formatError!));
        }

        var principalId = ServiceDataEditorAuthorization.ResolveOwnerSubject(context.User);
        if (string.IsNullOrWhiteSpace(principalId))
        {
            return (null, null, null, StandardErrorHelpers.CreateForbidden(
                context,
                "An authenticated identity is required to inspect a replica conflict receipt."));
        }

        return (serviceValidationResult.Service, serviceValidationResult.Snapshot, principalId, null);
    }

    private static ReplicaConflictReceiptResponse BuildConflictReceiptResponse(ReplicaConflictRecord record)
    {
        var isSettled = record.Status == ReplicaConflictStatus.Resolved && !record.FinalizationPending;
        var status = isSettled
            ? "resolved"
            : record.Status == ReplicaConflictStatus.Deferred && !record.FinalizationPending
                ? "deferred"
                : "pending";

        return new ReplicaConflictReceiptResponse
        {
            ConflictId = record.ConflictId,
            ReplicaId = record.ReplicaId,
            LayerId = record.LayerId,
            ObjectId = record.ObjectId,
            Status = status,
            Resolved = isSettled,
            DetectedAt = record.DetectedAt.ToUnixTimeMilliseconds(),
            ResolvedAt = isSettled ? record.ResolvedAt?.ToUnixTimeMilliseconds() : null,
            ResolvedServerGeneration = isSettled ? record.ResolvedServerGeneration : null,
        };
    }

    private static IResult ConflictReceiptNotFound(HttpContext context, ConflictReceiptRoute route)
        => StandardErrorHelpers.CreateNotFound(context, $"Conflict '{route.ConflictId}' was not found for replica '{route.ReplicaId}'.");

    internal readonly record struct ConflictReceiptRoute(string ServiceId, string ReplicaId, string ConflictId);

    private readonly record struct OwnedReplicaReceiptContext(
        ConflictReceiptRoute Route,
        ReplicaRecord Replica,
        ReplicaLayerV2[] Layers);
}
