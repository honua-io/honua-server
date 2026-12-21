// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Core.Configuration;
using System.Collections.Immutable;
using Honua.Infrastructure.Licensing;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

// Behavior reference: Replication durability
// Uses IChangeTracker for monotonic generation counters and incremental delta extraction

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    // The Idempotency-Key header and editsUploadId must agree when both are present.
    private static bool TryResolveReplicaUploadKey(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values,
        out string? key,
        out string? error)
    {
        if (!ApplyEditsIdempotency.TryResolveKey(context, out var headerKey, out error))
        {
            key = null;
            return false;
        }

        string? uploadIdKey = null;
        var uploadId = GetValueString(values, "editsUploadID");
        if (uploadId is not null && !ApplyEditsIdempotency.TryValidateKey(uploadId, "editsUploadID", out uploadIdKey, out error))
        {
            key = null;
            return false;
        }

        if (headerKey is not null && uploadIdKey is not null && !string.Equals(headerKey, uploadIdKey, StringComparison.Ordinal))
        {
            key = null;
            error = $"The {ApplyEditsIdempotency.HeaderName} header and editsUploadID must match when both are supplied.";
            return false;
        }

        key = headerKey ?? uploadIdKey;
        return true;
    }

    private static FeatureServerReplicaServerStateCapturer CreateReplicaServerStateCapturer(
        HttpContext context,
        IReadOnlyList<ReplicaLayerV2> replicaLayers)
    {
        var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var filterExpressionService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var resourcesByPublicLayerId = replicaLayers
            .DistinctBy(static layer => layer.PublicLayerId)
            .ToDictionary(static layer => layer.PublicLayerId, static layer => layer.Resource);
        return new FeatureServerReplicaServerStateCapturer(featureReader, filterExpressionService, resourcesByPublicLayerId);
    }

    // Never regress a replica's stored sync watermark backwards when an older replicaServerGen retry is windowed.
    internal static long ClampDownloadWatermark(long currentLastSyncGeneration, long downloadThroughGeneration)
        => Math.Max(currentLastSyncGeneration, downloadThroughGeneration);

    // Hash the effective rollback semantics so omitted rollbackOnFailure (which defaults to true) matches explicit true and never collides with explicit false.
    internal static string ComputeReplicaUploadFingerprint(
        string syncDirection,
        bool rollbackOnFailure,
        bool lastWriteWins,
        string editsJson)
    {
        var material = string.Concat(
            syncDirection.Trim().ToLowerInvariant(), "\n",
            rollbackOnFailure ? "rollback" : "best-effort", "\n",
            lastWriteWins ? "lastWriteWins" : "manualReview", "\n",
            editsJson);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
    }

    private static string FingerprintUploadKey(string fingerprint, long uploadCursor)
        => string.Concat("fingerprint:", fingerprint, ":", uploadCursor.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // The receipt write is refused when another request owns the key, so an expired reservation cannot overwrite a newer one.
    private static Task RecordReplicaUploadAsync(
        DistributedReplicaUploadIdempotencyStore? store,
        ReplicaUploadIdempotencyScope? scope,
        string? reservationToken,
        ReplicaUploadRecord record)
        => store is not null && scope is { } heldScope && reservationToken is not null
            ? store.RecordAsync(heldScope, reservationToken, record)
            : Task.CompletedTask;

    // Release compares and deletes only this request's token, so it cannot discard a recorded upload or another request's reservation.
    private static Task ReleaseReplicaUploadReservationAsync(
        DistributedReplicaUploadIdempotencyStore? store,
        ReplicaUploadIdempotencyScope? scope,
        string? reservationToken)
        => store is not null && scope is { } heldScope && reservationToken is not null
            ? store.ReleaseAsync(heldScope, reservationToken)
            : Task.CompletedTask;

    // An unrecognized conflictHandling value is a bad request, not a silent last-write-wins, so a misspelled manual review is not committed.
    private static bool TryParseConflictHandling(
        IReadOnlyDictionary<string, StringValues> values,
        out bool lastWriteWins,
        out string? error)
    {
        lastWriteWins = true;
        error = null;

        var raw = GetValueString(values, "conflictHandling");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "lastwritewins":
                lastWriteWins = true;
                return true;
            case "manualreview":
                lastWriteWins = false;
                return true;
            default:
                error = "conflictHandling must be either 'lastWriteWins' or 'manualReview'.";
                return false;
        }
    }

    private static SynchronizeReplicaConflict[]? MapSyncConflicts(
        ImmutableArray<ReplicaSyncConflict> conflicts)
    {
        if (conflicts.IsDefaultOrEmpty)
        {
            return null;
        }

        var result = new SynchronizeReplicaConflict[conflicts.Length];
        for (var i = 0; i < conflicts.Length; i++)
        {
            var conflict = conflicts[i];
            result[i] = new SynchronizeReplicaConflict
            {
                LayerId = conflict.PublicLayerId,
                ObjectId = conflict.ObjectId,
                ConflictType = (int)conflict.ConflictType,
                Applied = conflict.Applied,
                ConflictId = conflict.ConflictId,
                EditIndex = conflict.EditIndex
            };
        }

        return result;
    }

    // Conflict snapshots keep Z and M because a keep-server or merge writes that snapshot back, and dropping the ordinates would flatten a 3D or measured feature.
    internal static string CaptureStateEnvelope(Honua.Core.Features.FeatureStore.Domain.Feature feature)
    {
        var geometry = GeoServicesGeometryConverter.ConvertWkbToGeoServicesGeometry(
            feature.Geometry, srid: null, geometryLimits: null, includeZ: true, includeM: true);
        // A stored feature is a complete snapshot. Preserve an explicit null geometry so a later
        // keep-server resolution can clear a geometry that the client added after this snapshot.
        return SerializeStateEnvelope(feature.Attributes, geometry, includeGeometry: true);
    }

    // A geometry-only divergence is refined to a geometry conflict once both snapshots exist, and a conflict that cannot be loaded or has neither side captured is left unchanged.
    private static async Task<Dictionary<(int PublicLayerId, int EditIndex), ReplicaConflictType>> AttachConflictStatesAsync(
        IReplicaConflictRepository conflictRepository,
        ImmutableArray<ReplicaSyncConflict> conflicts,
        ImmutableArray<ReplicaUploadLayerEdits> layerEdits,
        IReadOnlyDictionary<(int PublicLayerId, long ObjectId), string> serverStates,
        CancellationToken cancellationToken)
    {
        var refinedTypes = new Dictionary<(int PublicLayerId, int EditIndex), ReplicaConflictType>();
        var clientStates = BuildClientConflictStates(layerEdits);
        foreach (var conflict in conflicts)
        {
            if (conflict.ConflictId is not { Length: > 0 } conflictId)
            {
                continue;
            }

            var key = (conflict.PublicLayerId, conflict.ObjectId);
            // Keyed by request slot, not by object id: a payload may carry several updates for the same
            // object, and keying by id left every one of that object's records holding the LAST
            // envelope — so accepting an earlier conflict wrote the later edit instead of the client
            // intent the operator reviewed.
            clientStates.TryGetValue((conflict.PublicLayerId, conflict.EditIndex), out var clientState);
            serverStates.TryGetValue(key, out var serverState);
            if (clientState is null && serverState is null)
            {
                continue;
            }

            var record = await conflictRepository.GetAsync(conflictId, cancellationToken).ConfigureAwait(false);
            if (record is not { } existing)
            {
                continue;
            }

            // Refine the sync service's operation-only classification now that the geometry/attribute
            // values are available: attributes-agree + geometry-differs is a geometry conflict.
            var refinedType = ReplicaConflictClassifier.Refine(existing.ConflictType, clientState, serverState);
            if (refinedType != existing.ConflictType)
            {
                refinedTypes[(conflict.PublicLayerId, conflict.EditIndex)] = refinedType;
            }

            // Guarded, column-scoped update rather than a whole-record upsert: an operator can resolve
            // this conflict the moment it is listed, while this post-processing is still running, and
            // writing the record back from the read above would reopen that resolution.
            await conflictRepository.TryUpdateDetectionStateAsync(
                new ReplicaConflictDetectionUpdate(
                    conflictId,
                    refinedType,
                    clientState,
                    serverState,
                    ClientEditApplied: null),
                cancellationToken).ConfigureAwait(false);
        }

        return refinedTypes;
    }

    private static Dictionary<(int PublicLayerId, int EditIndex), string> BuildClientConflictStates(
        ImmutableArray<ReplicaUploadLayerEdits> layerEdits)
    {
        var states = new Dictionary<(int, int), string>();
        foreach (var layer in layerEdits)
        {
            var edits = layer.Edits.IsDefault ? ImmutableArray<ReplicaUploadEdit>.Empty : layer.Edits;
            // Keyed by request slot so several operations on the same object each keep their own
            // envelope.
            foreach (var edit in edits
                         .Select((edit, slot) => (
                             Slot: slot,
                             ObjectId: edit.ObjectId,
                             Feature: edit.Payload as GeoServicesFeature))
                         .Where(edit => edit.ObjectId.HasValue && edit.Feature is not null))
            {
                states[(layer.PublicLayerId, edit.Slot)] =
                    SerializeStateEnvelope(
                        edit.Feature!.Attributes,
                        edit.Feature.Geometry,
                        edit.Feature.IncludeGeometry);
            }
        }

        return states;
    }

    // Omitting geometry means an attribute-only update, while a present null clears the geometry.
    internal static string SerializeStateEnvelope(
        IReadOnlyDictionary<string, object?> attributes,
        GeoServicesGeometry? geometry,
        bool includeGeometry)
    {
        var attributeMap = attributes as Dictionary<string, object?> ?? new Dictionary<string, object?>(attributes);
        var attributesJson = System.Text.Json.JsonSerializer.Serialize(
            attributeMap, FeatureServerJsonContext.Default.DictionaryStringObject);
        if (!includeGeometry)
        {
            return $"{{\"attributes\":{attributesJson}}}";
        }

        if (geometry is null)
        {
            return $"{{\"attributes\":{attributesJson},\"geometry\":null}}";
        }

        var geometryJson = System.Text.Json.JsonSerializer.Serialize(
            geometry, FeatureServerJsonContext.Default.GeoServicesGeometry);
        return $"{{\"attributes\":{attributesJson},\"geometry\":{geometryJson}}}";
    }
}
