// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> ExecuteAppendAsync(
        HttpContext context,
        string serviceId,
        int layerId,
        MetadataV2Layer publication,
        MetadataV2Service service,
        MetadataV2Object resource,
        IReadOnlyDictionary<string, StringValues> values,
        GeoServicesFeature[] features,
        CancellationToken cancellationToken)
    {
        if (!ApplyEditsIdempotency.TryResolveKey(context, out var appendIdempotencyKey, out var appendIdempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, appendIdempotencyError!);
        }

        if (!TryReadAppendOptions(values, out var appendOptions, out var optionsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid append request",
                [optionsError ?? "Invalid append parameter."]);
        }

        var unsupported = FindUnsupportedAppendControl(values);
        if (unsupported is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"{unsupported} is not supported",
                [$"Omit {unsupported}. Append applies the edits array directly."]);
        }

        if (GeoServicesEditInputSpatialReference.Apply(GetValueString(values, "inSR"), features) is { } inSrError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid append request", [inSrError]);
        }

        // Resolve gdbVersion before the upsert match read: matches must be found within
        // the named version and the resulting adds/updates must be written there, never DEFAULT.
        var gdbVersion = GetValueString(values, "gdbVersion");
        var (versionContext, versionError) = await FeatureServerVersioning.ResolveEditVersionAsync(
            context, gdbVersion, cancellationToken).ConfigureAwait(false);
        if (versionError != null)
        {
            return versionError;
        }

        MetadataV2Object? callerResource = null;
        int? upsertStorageLayerId = null;
        if (appendOptions.Upsert)
        {
            if (string.IsNullOrWhiteSpace(appendOptions.UpsertMatchingField))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid append request",
                    ["upsertMatchingField is required when upsert is true."]);
            }

            callerResource = await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
            if (!IsAppendMatchField(callerResource, appendOptions.UpsertMatchingField))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid upsertMatchingField",
                    [$"Field '{appendOptions.UpsertMatchingField}' does not exist on the layer."]);
            }

            var updateAccessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource, AuthorizationOperation.Update, service, cancellationToken).ConfigureAwait(false);
            if (updateAccessError != null)
            {
                return updateAccessError;
            }

            var updateRbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                resource,
                service,
                AuthorizationOperation.Update,
                cancellationToken).ConfigureAwait(false);
            if (updateRbacError != null)
            {
                return updateRbacError;
            }

            var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ManagedWriteStorage.SourceTableOf(snapshot, publication) is not null)
            {
                return PublicationEditStore.Refusal(context);
            }

            upsertStorageLayerId = ResolveFeatureServerStorageLayerIdV2(snapshot, publication, resource);
            if (upsertStorageLayerId is null)
            {
                var layerName = resource.Metadata.Name.Length == 0
                    ? layerId.ToString(CultureInfo.InvariantCulture)
                    : resource.Metadata.Name;
                return StandardErrorHelpers.CreateNotFound(context,
                    $"Layer '{layerName}' is not bound to a storage layer.");
            }
        }

        IApplyEditsIdempotencyStore? idempotencyStore = null;
        ApplyEditsIdempotencyScope? heldReservation = null;
        string? heldReservationToken = null;
        if (appendIdempotencyKey is not null)
        {
            if (IdempotencyCaller.Resolve(context) is not { } caller)
            {
                return StandardErrorHelpers.CreateBadRequest(context, IdempotencyCaller.UnbindableCallerMessage);
            }

            idempotencyStore = context.RequestServices.GetRequiredService<IApplyEditsIdempotencyStore>();
            var idempotencyScope = new ApplyEditsIdempotencyScope(
                serviceId,
                layerId,
                caller,
                new ApplyEditsRequestIdentity(
                    appendIdempotencyKey,
                    ApplyEditsRequestFingerprint.Of("append", values)));

            var replay = await idempotencyStore.TryGetAppendAsync(idempotencyScope, cancellationToken).ConfigureAwait(false);
            if (replay is not null && !replay.IsFor(idempotencyScope))
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ReusedKeyConflictMessage);
            }

            if (replay is { } recorded)
            {
                return Results.Json(
                    recorded.Response,
                    FeatureServerJsonContext.Default.AppendResponse,
                    contentType: "application/json");
            }

            var reservationToken = await idempotencyStore.TryReserveAsync(idempotencyScope, cancellationToken).ConfigureAwait(false);
            if (reservationToken is null)
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
            }

            heldReservation = idempotencyScope;
            heldReservationToken = reservationToken;
        }

        using var writer = new AppendWriter(context, new AppendWriteRequest(serviceId, layerId, features)
        {
            RollbackOnFailure = appendOptions.RollbackOnFailure,
            SkipInserts = appendOptions.SkipInserts,
            GdbVersion = gdbVersion,
            Claim = heldReservation is { } claimScope && heldReservationToken is { } claimToken
                ? idempotencyStore!.ClaimReceipt(claimScope, claimToken)
                : null,
            Upsert = appendOptions.Upsert
                ? new AppendUpsert(publication, new AppendUpsertTarget(callerResource!, upsertStorageLayerId!.Value, versionContext)
                {
                    Features = features,
                    MatchingField = appendOptions.UpsertMatchingField!,
                    UnmaskedResource = resource,
                })
                {
                    MatchField = MatchFieldOf(resource, appendOptions.UpsertMatchingField!),
                }
                : null,
        });
        try
        {
            var (result, partition) = await writer.WriteAsync(cancellationToken).ConfigureAwait(false);

            if (result is Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse> jsonResult &&
                jsonResult.Value != null)
            {
                var appendResponse = CreateAppendResponse(jsonResult.Value, partition);
                if (idempotencyStore is not null &&
                    heldReservation is { } recordScope &&
                    heldReservationToken is { } recordToken)
                {
                    if (HasCommittedEditResult(jsonResult.Value) || (jsonResult.Value.Success && features.Length == 0))
                    {
                        await idempotencyStore.SetAppendAsync(recordScope, recordToken, appendResponse, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    else if (!HasCommitOutcomeUnknown(jsonResult.Value))
                    {
                        writer.Outcome.MayHaveCommitted = false;
                    }
                }

                return Results.Json(
                    appendResponse,
                    FeatureServerJsonContext.Default.AppendResponse,
                    contentType: "application/json");
            }

            if (ResolveLayerResultStatusCode(result) is >= 400 and < 500)
            {
                writer.Outcome.MayHaveCommitted = false;
            }

            // If the edit handler returned a non-JSON error response, pass it through
            return result;
        }
        finally
        {
            if (idempotencyStore is not null &&
                heldReservation is { } releaseScope &&
                heldReservationToken is { } releaseToken &&
                !writer.Outcome.MayHaveCommitted)
            {
                await idempotencyStore.ReleaseAsync(releaseScope, releaseToken).ConfigureAwait(false);
            }
        }
    }
}
