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
    private static async Task<IResult> HandleServiceAppend(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.append");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var authorizationError = await RequireServiceWriteAccessBeforeBodyAsync(serviceId, context, cancellationToken);
        if (authorizationError != null)
        {
            return authorizationError;
        }

        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid append request",
                [readError ?? "Invalid request body."]);
        }

        // Determine target layer from request or default to layer 0. A malformed
        // layerId must be rejected rather than silently appending to layer 0.
        var layerIdStr = GetValueString(values, "layerId");
        var layerId = 0;
        if (!string.IsNullOrWhiteSpace(layerIdStr))
        {
            if (!int.TryParse(layerIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid layerId parameter",
                    ["layerId must be an integer layer id."]);
            }

            layerId = parsed;
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Insert, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // Per-operation authorization (BH3-001/BH3-014): append inserts features.
        var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            resource,
            service,
            AuthorizationOperation.Insert,
            cancellationToken);
        if (rbacError != null)
        {
            return rbacError;
        }

        var (features, parseError) = TryParseEditsArray(values, context);
        if (parseError != null)
        {
            return parseError;
        }

        return await ExecuteAppendAsync(
            context,
            serviceId,
            layerId,
            validationResult.Publication!,
            service,
            resource,
            values,
            features ?? [],
            cancellationToken);
    }

    internal static async Task<IResult> HandleLayerAppend(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.layerAppend");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var authorizationError = await RequireLayerWriteAccessBeforeBodyAsync(serviceId, layerId, context, cancellationToken);
        if (authorizationError != null)
        {
            return authorizationError;
        }

        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid append request",
                [readError ?? "Invalid request body."]);
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Insert, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // Per-operation authorization (BH3-001/BH3-014): append inserts features.
        var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            resource,
            service,
            AuthorizationOperation.Insert,
            cancellationToken);
        if (rbacError != null)
        {
            return rbacError;
        }

        var (features, parseError) = TryParseEditsArray(values, context);
        if (parseError != null)
        {
            return parseError;
        }

        return await ExecuteAppendAsync(
            context,
            serviceId,
            layerId,
            validationResult.Publication!,
            service,
            resource,
            values,
            features ?? [],
            cancellationToken);
    }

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

    private static async Task<IResult> HandleCalculate(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.calculate");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        if (!ApplyEditsIdempotency.TryResolveKey(context, out var calculateIdempotencyKey, out var calculateIdempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, calculateIdempotencyError!);
        }

        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var publication = validationResult.Publication!;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Update, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // Per-operation authorization (BH3-001/BH3-014): calculate is a bulk field update.
        var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            resource,
            service,
            AuthorizationOperation.Update,
            cancellationToken);
        if (rbacError != null)
        {
            return rbacError;
        }

        // Calculate is a bulk field update; enforce the same Pro FeatureServer-editing
        // entitlement as every other FeatureServer write entrypoint before doing
        // any read work (the shared edits handler re-checks it per batch below).
        var licenseError = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.FeatureServerEditsKey, "FeatureServer editing");
        if (licenseError != null)
        {
            return licenseError;
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = ResolveFeatureServerStorageLayerIdV2(snapshot, publication, resource);
        if (storageLayerId is null)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
        }

        if (FeatureServerEditRefusals.ForSourceTable(context, snapshot, publication) is { } sourceTableRefusal)
        {
            return sourceTableRefusal;
        }

        IReadOnlyDictionary<string, StringValues> values = ToCaseInsensitiveDictionary(context.Request.Query);
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
            }

            var mergedValues = ToCaseInsensitiveDictionary(context.Request.Query);
            foreach (var pair in bodyValues)
            {
                mergedValues[pair.Key] = pair.Value;
            }

            values = mergedValues;
        }

        var calculateIdempotency = new ApplyEditsIdempotencyChoice(
            calculateIdempotencyKey,
            calculateIdempotencyKey is null ? null : ApplyEditsRequestFingerprint.Of("calculate", values));

        var calcExpression = GetValueString(values, "calcExpression");
        if (string.IsNullOrWhiteSpace(calcExpression))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "calcExpression parameter is required");
        }

        // Parse calcExpression as JSON array of {field, sqlExpression} or {field, value}.
        if (!TryParseCalcExpressionEntries(calcExpression, out var expressions))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid calcExpression parameter",
                ["calcExpression must be a valid JSON array of {field, sqlExpression} or {field, value} objects."]);
        }

        if (expressions.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "calcExpression must contain at least one expression");
        }

        // Validate each expression
        var parsedExpressions = new List<(string Field, object? Value, bool HasValue, string? SqlExpression)>();
        foreach (var expr in expressions)
        {
            if (string.IsNullOrWhiteSpace(expr.Field))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Each calcExpression entry must have a 'field' property");
            }

            if (!expr.HasValue && string.IsNullOrWhiteSpace(expr.SqlExpression))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"calcExpression entry for field '{expr.Field}' must have a 'value' or 'sqlExpression' property");
            }

            if (expr.HasValue)
            {
                parsedExpressions.Add((expr.Field, expr.Value, true, null));
            }
            else if (!TryValidateCalcExpression(expr.SqlExpression!, out var parseError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Unsupported expression for field '{expr.Field}'",
                    [parseError ?? "Expression is not supported."]);
            }
            else
            {
                parsedExpressions.Add((expr.Field, null, false, expr.SqlExpression));
            }
        }

        // Hidden schema fields and request-scoped field masks are neither calculate inputs nor outputs, and are
        // reported as missing fields. The candidate read returns the full attribute bag, so a sqlExpression could
        // otherwise copy a publisher-hidden value into a visible field.
        var unavailableFields = resource.SchemaFields
            .Where(static field => field.Hidden)
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var maskSource = context.RequestServices.GetService<IFieldMaskSource>();
        if (maskSource is not null)
        {
            unavailableFields.UnionWith(await maskSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false));
        }

        var availableFields = resource.SchemaFields
            .Select(static field => field.Name)
            .Where(name => !unavailableFields.Contains(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, _, _, sqlExpression) in parsedExpressions)
        {
            if (!availableFields.Contains(field))
            {
                return StandardErrorHelpers.CreateBadRequest(context, $"Field '{field}' does not exist in layer {layerId}.");
            }

            if (IsFeatureIdentifier(resource, field))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context, $"Field '{field}' identifies the feature and cannot be calculated.");
            }

            if (sqlExpression is null)
            {
                continue;
            }

            if (!TryInspectCalcExpression(sqlExpression, out var sourceFields, out var sourceError))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Unsupported expression for field '{field}'",
                    [sourceError ?? "Expression is not supported."]);
            }

            if (sourceFields.FirstOrDefault(sourceField => !availableFields.Contains(sourceField)) is { } missingSource)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context, $"Field '{missingSource}' does not exist in layer {layerId}.");
            }
        }

        // Resolve gdbVersion before any read: the candidate read must see the named
        // version's rows and the update batches must target that version, never DEFAULT.
        var gdbVersion = GetValueString(values, "gdbVersion");
        var (versionContext, versionError) = await FeatureServerVersioning.ResolveEditVersionAsync(
            context, gdbVersion, cancellationToken).ConfigureAwait(false);
        if (versionError != null)
        {
            return versionError;
        }

        // Build optional WHERE filter
        var whereClause = GetValueString(values, "where");
        var versioned = versionContext is { IsDefault: false };
        var baseQuery = new FeatureQuery
        {
            VersionContext = versioned ? versionContext : null,
            IncludeReadStateToken = !versioned
        };
        var (query, whereError) = ApplyCalculateWhereFilter(
            context, resource.WithSchemaFieldsHidden(unavailableFields), (whereClause, baseQuery));
        if (whereError is not null)
        {
            return whereError;
        }

        var maxRecordCount = EffectiveLimits.For(context.RequestServices).Query.MaxRecordCount;
        // Query one row beyond the transfer limit so a truncated match set is
        // rejected up front instead of silently calculating only the first page.
        query = query with { Limit = maxRecordCount + 1 };

        // Query features to update via the routed feature reader so bound providers and
        // read security policies apply consistently with FeatureServer query/analytics paths.
        var featureReader = await ResolveAnalyticsFeatureReaderAsync(
            context, snapshot, service, resource, publication, storageLayerId.Value, cancellationToken).ConfigureAwait(false);
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var editsHandler = context.RequestServices.GetRequiredService<FeatureServerEditsHandler>();
        var editLimits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Edits;
        var batchSize = Math.Max(1, Math.Min(editLimits.MaxFeaturesPerEdit, editLimits.MaxEditsPerTransaction));

        IApplyEditsIdempotencyStore? idempotencyStore = null;
        ApplyEditsIdempotencyScope? heldReservation = null;
        string? heldReservationToken = null;
        if (calculateIdempotency.Key is not null)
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
                new ApplyEditsRequestIdentity(calculateIdempotency.Key, calculateIdempotency.RequestFingerprint!));

            var replay = await idempotencyStore.TryGetCalculateAsync(idempotencyScope, cancellationToken).ConfigureAwait(false);
            if (replay is not null && !replay.IsFor(idempotencyScope))
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ReusedKeyConflictMessage);
            }

            if (replay is { } recorded)
            {
                return Results.Json(
                    recorded.Response,
                    FeatureServerJsonContext.Default.CalculateResponse,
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

        var claim = heldReservation is { } claimScope && heldReservationToken is { } claimToken
            ? idempotencyStore!.ClaimReceipt(claimScope, claimToken)
            : null;

        // Each update carries the state token of the row its expressions were evaluated on, so a
        // row that another writer changed, or that stopped matching the where clause, fails the
        // write. The candidates are then re-read and re-evaluated, a bounded number of times.
        var mayHaveCommitted = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                QueryResult<Feature> queryResult;
                try
                {
                    queryResult = await featureReader.QueryAsync(storageLayerId.Value, query, cancellationToken).ConfigureAwait(false);
                }
                catch (MaskedFieldReferenceException ex)
                {
                    return StandardErrorHelpers.CreateQueryFailure(context, ex, "Failed to query calculate candidates.");
                }

                if (queryResult.Items.Length == 0)
                {
                    var emptyCalcResponse = new CalculateResponse { Success = true, UpdatedFeatureCount = 0 };
                    if (idempotencyStore is not null && heldReservation is { } emptyScope && heldReservationToken is { } emptyToken)
                    {
                        mayHaveCommitted = true;
                        await idempotencyStore.SetCalculateAsync(emptyScope, emptyToken, emptyCalcResponse, CancellationToken.None).ConfigureAwait(false);
                    }

                    return Results.Json(emptyCalcResponse, FeatureServerJsonContext.Default.CalculateResponse, contentType: "application/json");
                }

                if (queryResult.Items.Length > maxRecordCount || queryResult.HasMoreResults)
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Too many features match the calculate filter",
                        [$"The where clause matches more than {maxRecordCount} features; narrow the filter and retry."]);
                }

                var built = BuildCalculateUpdates(queryResult.Items, new CalculateExpressionPlan(parsedExpressions, objectIdFieldName, versioned ? CalculateRowGuard.VersionManaged : CalculateRowGuard.StateToken));
                if (built.Error is { } expressionError)
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        $"Unsupported expression for field '{expressionError.Field}'",
                        [expressionError.Message]);
                }

                // Apply the expressions per feature and route the writes through the shared
                // FeatureServer edit pipeline (attribute validation, attribute rules, plugin
                // hooks, mutation events, and output-cache invalidation) instead of writing
                // directly through IFeatureWriter.
                mayHaveCommitted = true;
                var outcome = await ApplyCalculateBatchesAsync(
                    context,
                    editsHandler,
                    serviceId,
                    layerId,
                    built.Updates! with { Claim = claim },
                    gdbVersion,
                    editLimits,
                    batchSize,
                    versioned,
                    cancellationToken).ConfigureAwait(false);
                mayHaveCommitted = outcome.MayHaveCommitted;
                if (!outcome.Conflicted)
                {
                    if (outcome.CommittedResponse is { } committedResponse &&
                        idempotencyStore is not null &&
                        heldReservation is { } recordScope &&
                        heldReservationToken is { } recordToken)
                    {
                        await idempotencyStore.SetCalculateAsync(recordScope, recordToken, committedResponse, CancellationToken.None).ConfigureAwait(false);
                    }

                    return outcome.Result;
                }

                if (attempt >= CalculateMaxAttempts)
                {
                    return StandardErrorHelpers.CreateConflict(context,
                        "Features matching the calculate filter kept changing during the calculate. Retry the request.");
                }
            }
        }
        finally
        {
            if (idempotencyStore is not null &&
                heldReservation is { } releaseScope &&
                heldReservationToken is { } releaseToken &&
                !mayHaveCommitted)
            {
                await idempotencyStore.ReleaseAsync(releaseScope, releaseToken).ConfigureAwait(false);
            }
        }
    }

    private static (FeatureQuery Query, IResult? Error) ApplyCalculateWhereFilter(
        HttpContext context,
        MetadataV2Object resource,
        (string? WhereClause, FeatureQuery Query) input)
    {
        if (string.IsNullOrWhiteSpace(input.WhereClause) || input.WhereClause == "1=1")
        {
            return (input.Query, null);
        }

        var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var parseResult = GeoServicesWhereClause.Parse(filterService, resource, input.WhereClause);
        if (!parseResult.IsSuccess)
        {
            return (input.Query, StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid where clause",
                [parseResult.ErrorMessage ?? "Invalid filter syntax."]));
        }

        if (parseResult.Expression is null)
        {
            return (input.Query, null);
        }

        // Reject predicates naming publisher-hidden fields so /calculate cannot act as a count/boolean oracle.
        var translationResult = filterService.Translate(parseResult.Expression, resource.WithoutHiddenSchemaFields());
        if (!translationResult.IsSuccess)
        {
            return (input.Query, StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid where clause",
                [translationResult.ErrorMessage ?? "Invalid filter syntax."]));
        }

        return (input.Query with { SqlFilter = translationResult.SqlFilter }, null);
    }

    // One calculate batch uses the pipeline transaction; further batches share a writer transaction so a later failure rolls back earlier batches, and a provider that cannot share a transaction refuses the split.
    private static async Task<CalculateOutcome> ApplyCalculateBatchesAsync(
        HttpContext httpContext,
        FeatureServerEditsHandler editsHandler,
        string serviceId,
        int layerId,
        CalculateUpdates updates,
        string? gdbVersion,
        EditLimits editLimits,
        int batchSize,
        bool versioned,
        CancellationToken cancellationToken)
    {
        if (updates.Length <= batchSize)
        {
            var single = await ApplyCalculateBatchLoopAsync(
                editsHandler,
                serviceId,
                layerId,
                updates,
                gdbVersion,
                editLimits,
                batchSize,
                ambient: null,
                cancellationToken).ConfigureAwait(false);
            if (single.Conflicted)
            {
                return CalculateOutcome.Conflict(single.Result!);
            }

            var committed = single.Succeeded
                ? new CalculateResponse { Success = true, UpdatedFeatureCount = single.UpdatedCount }
                : null;
            return CalculateOutcome.Final(single.Result!, single.MayHaveCommitted, committed);
        }

        if (versioned)
        {
            return CalculateOutcome.Final(StandardErrorHelpers.CreateBadRequest(
                httpContext,
                "Too many features for one versioned calculate",
                ["A versioned calculate that exceeds one edit batch cannot be applied atomically. Narrow the where clause and retry."]));
        }

        IFeatureWriterTransaction transaction;
        try
        {
            transaction = await editsHandler.BeginSharedEditTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return CalculateOutcome.Final(StandardErrorHelpers.CreateBadRequest(
                httpContext,
                "Too many features for one calculate",
                ["This provider cannot apply a calculate across multiple edit batches in one transaction. Narrow the where clause and retry."]));
        }

        var state = new SharedCalculateTransactionState();
        var result = await RunInSharedEditTransactionAsync(
            new SharedEditTransactionWork
            {
                EditsHandler = editsHandler,
                Transaction = transaction,
                StageAsync = async (ambient, ct) =>
                {
                    var batchResult = await ApplyCalculateBatchLoopAsync(
                        editsHandler,
                        serviceId,
                        layerId,
                        updates,
                        gdbVersion,
                        editLimits,
                        batchSize,
                        ambient,
                        ct).ConfigureAwait(false);
                    state.Conflicted = batchResult.Conflicted;
                    if (!batchResult.Succeeded)
                    {
                        return SharedEditStage.ReturnWithoutCommit(batchResult.Result!);
                    }

                    state.CommitAttempted = true;
                    state.CommittedResponse = new CalculateResponse { Success = true, UpdatedFeatureCount = batchResult.UpdatedCount };
                    return SharedEditStage.CommitThenReturn(
                        CalculateSucceeded(batchResult.UpdatedCount),
                        updates.Claim is { } claim
                            ? new AmbientEditAnswer(claim, DistributedApplyEditsIdempotencyStore.EncodeCalculate(claim.RequestFingerprint, state.CommittedResponse))
                            : null);
                },
                CommitOutcomeUnknown = () =>
                {
                    state.CommitUnknown = true;
                    state.CommittedResponse = null;
                    return CalculateUpdatedNothing();
                },
                Superseded = () =>
                {
                    state.CommittedResponse = null;
                    return StandardErrorHelpers.CreateConflict(httpContext, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
                },
            },
            cancellationToken).ConfigureAwait(false);
        if (state.Conflicted)
        {
            return CalculateOutcome.Conflict(result);
        }

        if (state.CommitUnknown)
        {
            return CalculateOutcome.Final(result, mayHaveCommitted: true);
        }

        return state.CommitAttempted && state.CommittedResponse is not null
            ? CalculateOutcome.Final(result, mayHaveCommitted: true, state.CommittedResponse)
            : CalculateOutcome.Final(result, mayHaveCommitted: false);
    }

    private sealed class SharedCalculateTransactionState
    {
        public bool Conflicted { get; set; }

        public bool CommitAttempted { get; set; }

        public bool CommitUnknown { get; set; }

        public CalculateResponse? CommittedResponse { get; set; }
    }

    private static async Task<(IResult? Result, int UpdatedCount, bool Succeeded, bool Conflicted, bool MayHaveCommitted)> ApplyCalculateBatchLoopAsync(
        FeatureServerEditsHandler editsHandler,
        string serviceId,
        int layerId,
        CalculateUpdates updates,
        string? gdbVersion,
        EditLimits editLimits,
        int batchSize,
        AmbientFeatureEditTransaction? ambient,
        CancellationToken cancellationToken)
    {
        var updatedCount = 0;
        for (var offset = 0; offset < updates.Length; offset += batchSize)
        {
            var batch = updates.Slice(offset..Math.Min(offset + batchSize, updates.Length));
            var applyRequest = new ApplyEditsRequest
            {
                Updates = batch.Features,
                RollbackOnFailure = true,
                GdbVersion = gdbVersion,
                Preconditions = batch.Preconditions is { } preconditions ? [.. preconditions] : default
            };
            // HandleCalculate holds the key for the whole operation. A shared transaction commits the answer itself.
            var receipt = ambient is null ? EditReceipt.ForCalculate(updates.Claim) : null;
            var batchResult = await editsHandler.HandleApplyEditsAsync(
                serviceId,
                layerId,
                applyRequest,
                editLimits,
                new ApplyEditsIdempotencyChoice(null) { WriteOutcome = new EditWriteOutcome { Receipt = receipt } },
                ambient,
                cancellationToken).ConfigureAwait(false);

            if (batchResult is not Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse> jsonResult ||
                jsonResult.Value is null)
            {
                var statusCode = ResolveLayerResultStatusCode(batchResult);
                var batchMayHaveCommitted = statusCode is not (>= 400 and < 500);
                // Nothing from this request stays committed when the batches share a transaction,
                // so the protocol error can be returned as-is. Independent batches still report a
                // partial calculate once an earlier batch has committed.
                if (ambient is not null || updatedCount == 0)
                {
                    return (batchResult, 0, false, false, ambient is null && batchMayHaveCommitted);
                }

                return (CalculateFailure(), updatedCount, false, false, true);
            }

            var batchResponse = jsonResult.Value;
            if (!batchResponse.Success)
            {
                var conflicted = batchResponse.UpdateResults?.Any(static r => IsCandidateChanged(r.Error?.Code)) == true;
                if (ambient is not null)
                {
                    return (CalculateFailure(), 0, false, conflicted, false);
                }

                var committedBeforeFailure = updatedCount;
                var batchCommitted = batchResponse.UpdateResults?.Count(static r => r.Success) ?? 0;
                var batchCommitUnknown = batchResponse.UpdateResults?.Any(
                    static r => r.Error?.Code == GeoServicesEditErrorCodes.CommitOutcomeUnknown) == true;
                updatedCount += batchCommitted;
                var mayHaveCommitted = updatedCount > 0 || batchCommitUnknown;
                return (CalculateFailure(updatedCount), updatedCount, false, conflicted && committedBeforeFailure == 0 && !mayHaveCommitted, mayHaveCommitted);
            }

            updatedCount += batchResponse.UpdateResults?.Count(static r => r.Success) ?? 0;
        }

        if (ambient is not null)
        {
            return (null, updatedCount, true, false, false);
        }

        return (Results.Json(
            new CalculateResponse { Success = true, UpdatedFeatureCount = updatedCount },
            FeatureServerJsonContext.Default.CalculateResponse,
            contentType: "application/json"), updatedCount, true, false, true);

        static IResult CalculateFailure(int updatedCount = 0)
            => Results.Json(
                new CalculateResponse { Success = false, UpdatedFeatureCount = updatedCount },
                FeatureServerJsonContext.Default.CalculateResponse,
                contentType: "application/json");
    }

    private static async Task<IResult> HandleQueryDomains(
        string serviceId,
        HttpContext context,
        [FromServices] ICommonQueryValidator queryValidator)
    {
        var cancellationToken = GetTimeoutAwareCancellationToken(context);

        // GSR services accept BOTH GET and POST for queryDomains; clients POST large
        // layers arrays that exceed URL limits. Merge the form body
        // over the query string so both methods share this read-only handler.
        var values = ToCaseInsensitiveDictionary(context.Request.Query);
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, bodyReadError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(bodyReadError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    [bodyReadError ?? "Invalid request body."]);
            }

            foreach (var pair in bodyValues)
            {
                values[pair.Key] = pair.Value;
            }
        }

        if (!TryValidateAllowedParameters(values, queryValidator, AllowedQueryParameters.QueryDomains, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var requestedFormat = GetValueString(values, "f");
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "queryDomains",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!serviceValidationResult.IsValid)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        if (!TryResolveRequestedServiceLayersV2(new(service, snapshot, context, values), out var selectedLayers, out _, out var selectionError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [selectionError ?? "Invalid layer selection."]);
        }

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            selectedLayers.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Metadata,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(selectedLayers.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        // A masked field's domain names the field and lists its coded values, so it is left out as a hidden field's is.
        var domainList = new List<DomainInfo>();
        foreach (var pair in FilterAccessibleLayersV2(access, snapshot, selectedLayers))
        {
            var schemaResource = await HideMaskedFieldsAsync(context, pair.Resource, cancellationToken).ConfigureAwait(false);
            domainList.AddRange(schemaResource.SchemaFields
                .Where(static field => !field.Hidden && field.Domain is not null)
                .Select(field => MapDomainInfoV2(pair.Publication, pair.Resource, field, snapshot)));
        }

        var domains = domainList.ToArray();

        var response = new QueryDomainsResponse
        {
            Domains = domains
        };

        scope.SetSuccess(domains.Length);
        return Results.Json(response, FeatureServerJsonContext.Default.QueryDomainsResponse, contentType: "application/json");
    }

    private static DomainInfo MapDomainInfoV2(
        MetadataV2Layer publication,
        MetadataV2Object resource,
        MetadataV2Field field,
        MetadataV2GraphSnapshot snapshot)
    {
        var domain = field.Domain!;
        var layerId = publication.LayerIndex ?? snapshot.ResolveStorageLayerId(resource) ?? -1;

        return new DomainInfo
        {
            Type = domain.Type,
            Name = domain.Name,
            FieldName = field.Name,
            FieldType = GeoServicesFieldConventions.MapFieldType(field.Type),
            LayerId = layerId,
            CodedValues = domain.CodedValues.Count == 0
                ? null
                : domain.CodedValues
                    .Select(static codedValue => new DomainCodedValueInfo
                    {
                        Name = codedValue.Name,
                        Code = codedValue.Code.Clone()
                    })
                    .ToArray(),
            Range = domain.Range is null
                ? null
                : domain.Range
                    .Select(static value => (object)value.Clone())
                    .ToArray(),
            MergePolicy = domain.MergePolicy,
            SplitPolicy = domain.SplitPolicy
        };
    }

    private static async Task<IResult> HandleQueryRelationships(
        string serviceId,
        HttpContext context,
        [FromServices] ICommonQueryValidator queryValidator)
    {
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.Relationships, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var requestedFormat = context.Request.Query.TryGetValue("f", out var formatValue)
            ? formatValue.ToString()
            : null;
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "relationships",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!serviceValidationResult.IsValid)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var allPairs = GetRoutableServicePublicationsV2(service, snapshot, context);

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            allPairs.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Metadata,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(allPairs.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        var accessibleLayers = await HideMaskedFieldsAsync(
            context, FilterAccessibleLayersV2(access, snapshot, allPairs), cancellationToken).ConfigureAwait(false);

        var response = new QueryRelationshipsResponse
        {
            Relationships = BuildServiceRelationshipResponseV2(accessibleLayers, snapshot)
        };

        scope.SetSuccess(response.Relationships?.Length ?? 0);
        return Results.Json(response, FeatureServerJsonContext.Default.QueryRelationshipsResponse, contentType: "application/json");
    }

    private static bool TryValidateCalcExpression(string expression, out string? error)
    {
        var parser = new CalcSqlExpressionParser(expression, new Dictionary<string, object?>(), validationOnly: true);
        return parser.TryParse(out _, out error);
    }

    internal static bool TryInspectCalcExpression(
        string expression,
        out IReadOnlyCollection<string> sourceFields,
        out string? error)
    {
        var parser = new CalcSqlExpressionParser(expression, new Dictionary<string, object?>(), validationOnly: true);
        var parsed = parser.TryParse(out _, out error);
        sourceFields = parser.SourceFields;
        return parsed;
    }

    internal static bool TryEvaluateCalcExpression(
        string expression,
        IReadOnlyDictionary<string, object?> attributes,
        out object? value,
        out string? error)
    {
        var parser = new CalcSqlExpressionParser(expression, ToCaseInsensitiveAttributes(attributes));
        return parser.TryParse(out value, out error);
    }

    private static Dictionary<string, object?> ToCaseInsensitiveAttributes(
        IReadOnlyDictionary<string, object?> attributes)
    {
        if (attributes is Dictionary<string, object?> dictionary
            && dictionary.Comparer == StringComparer.OrdinalIgnoreCase)
        {
            return dictionary;
        }

        var copy = new Dictionary<string, object?>(attributes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in attributes)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private static bool TryParseCalcExpressionEntries(string calcExpression, out CalcExpressionEntry[] expressions)
    {
        expressions = [];

        try
        {
            using var document = JsonDocument.Parse(calcExpression);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var parsedExpressions = new List<CalcExpressionEntry>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                string? field = null;
                if (element.TryGetProperty("field", out var fieldElement) &&
                    fieldElement.ValueKind != JsonValueKind.Null)
                {
                    if (fieldElement.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    field = fieldElement.GetString();
                }

                string? sqlExpression = null;
                if (element.TryGetProperty("sqlExpression", out var sqlExpressionElement) &&
                    sqlExpressionElement.ValueKind != JsonValueKind.Null)
                {
                    if (sqlExpressionElement.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    sqlExpression = sqlExpressionElement.GetString();
                }

                if (sqlExpression is null && element.TryGetProperty("expression", out var expressionElement) &&
                    expressionElement.ValueKind != JsonValueKind.Null)
                {
                    if (expressionElement.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    sqlExpression = expressionElement.GetString();
                }

                var hasValue = element.TryGetProperty("value", out var valueElement) &&
                               valueElement.ValueKind != JsonValueKind.Undefined;
                object? value = null;
                if (hasValue && !TryReadCalcValue(valueElement, out value))
                {
                    return false;
                }

                parsedExpressions.Add(new CalcExpressionEntry
                {
                    Field = field,
                    SqlExpression = sqlExpression,
                    HasValue = hasValue,
                    Value = value
                });
            }

            expressions = [.. parsedExpressions];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class CalcExpressionEntry
    {
        [System.Text.Json.Serialization.JsonPropertyName("field")]
        public string? Field { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("sqlExpression")]
        public string? SqlExpression { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("value")]
        public object? Value { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasValue { get; set; }
    }

    private static bool TryReadCalcValue(JsonElement element, out object? value)
    {
        value = null;
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
                value = element.GetString();
                return true;
            case JsonValueKind.True:
            case JsonValueKind.False:
                value = element.GetBoolean();
                return true;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var integer))
                {
                    value = integer;
                    return true;
                }

                if (element.TryGetDouble(out var number))
                {
                    value = number;
                    return true;
                }

                return false;
            default:
                return false;
        }
    }

    // The calculate evaluator accepts only value-producing SQL, so the operation cannot become a general SQL execution surface.
    private sealed partial class CalcSqlExpressionParser
    {
        internal const int MaxNestingDepth = 64;
        internal const int MaxExpressionLength = 64 * 1024;
        internal const int MaxFunctionArguments = 256;
        internal const int MaxOutputStringLength = 64 * 1024;

        private readonly string _expression;
        private readonly IReadOnlyDictionary<string, object?> _attributes;
        private readonly bool _validationOnly;
        private readonly HashSet<string> _sourceFields = new(StringComparer.OrdinalIgnoreCase);
        private int _position;
        private int _depth;
        private Token _current;

        public IReadOnlyCollection<string> SourceFields => _sourceFields;

        public CalcSqlExpressionParser(
            string expression,
            IReadOnlyDictionary<string, object?> attributes,
            bool validationOnly = false)
        {
            _expression = expression;
            _attributes = attributes;
            _validationOnly = validationOnly;
            _current = _expression.Length > MaxExpressionLength ? new(TokenKind.End, null) : NextToken();
        }

        public bool TryParse(out object? value, out string? error)
        {
            value = null;
            error = null;
            if (_expression.Length > MaxExpressionLength)
            {
                error = $"Expression exceeds the maximum length of {MaxExpressionLength} characters.";
                return false;
            }

            if (!TryParseConcat(out value, out error) || _current.Kind != TokenKind.End)
            {
                error ??= $"Expression '{_expression.Trim()}' is not a valid SQL scalar expression.";
                return false;
            }

            return true;
        }

        private bool TryParseConcat(out object? value, out string? error)
        {
            // Every nested level (top level, parentheses, function arguments) passes through here.
            if (_depth >= MaxNestingDepth)
            {
                value = null;
                error = $"Expression nesting exceeds the maximum depth of {MaxNestingDepth}.";
                return false;
            }

            _depth++;
            try
            {
                if (!TryParseAdditive(out value, out error)) return false;
                if (_current.Kind != TokenKind.Concat) return true;
                var result = ConsumeConcatChain(value);
                value = result.Value;
                error = result.Error;
                return result.Succeeded;
            }
            finally
            {
                _depth--;
            }
        }

        private bool TryParseAdditive(out object? value, out string? error)
        {
            if (!TryParseMultiplicative(out value, out error)) return false;
            while (_current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                var operation = _current.Kind;
                Advance();
                if (!TryParseMultiplicative(out var right, out error) ||
                    !TryApplyNumeric(operation, value, right, out value, out error)) return false;
            }
            return true;
        }

        private bool TryParseMultiplicative(out object? value, out string? error)
        {
            if (!TryParseUnary(out value, out error)) return false;
            while (_current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
            {
                var operation = _current.Kind;
                Advance();
                if (!TryParseUnary(out var right, out error) ||
                    !TryApplyNumeric(operation, value, right, out value, out error)) return false;
            }
            return true;
        }

        private bool TryParseUnary(out object? value, out string? error)
        {
            // Consecutive unary minus signs are folded iteratively, so they add no nesting.
            var negations = 0;
            while (_current.Kind == TokenKind.Minus)
            {
                negations++;
                Advance();
            }

            var parsed = TryParsePrimary(out var inner, out error);
            if (!parsed || negations == 0 || inner is null)
            {
                // SQL semantics: negating NULL yields NULL rather than failing the row.
                value = parsed ? inner : null;
                return parsed;
            }

            if (!TryGetDecimal(inner, out var number))
            {
                value = null;
                error = "Unary minus requires a numeric value.";
                return false;
            }

            value = negations % 2 == 0 ? number : -number;
            return true;
        }

        private bool TryParsePrimary(out object? value, out string? error)
        {
            value = null;
            error = null;
            if (_current.Kind == TokenKind.Number || _current.Kind == TokenKind.String)
            {
                value = _current.Value;
                Advance();
                return true;
            }

            if (_current.Kind != TokenKind.Identifier)
            {
                if (_current.Kind == TokenKind.LeftParen)
                {
                    Advance();
                    if (!TryParseConcat(out value, out error) || !Expect(TokenKind.RightParen, out error)) return false;
                    return true;
                }

                error = $"Unexpected token in expression '{_expression.Trim()}'.";
                return false;
            }

            var name = _current.Value as string ?? string.Empty;
            Advance();
            if (_current.Kind == TokenKind.LeftParen)
            {
                Advance();
                var arguments = new List<object?>();
                if (_current.Kind != TokenKind.RightParen)
                {
                    do
                    {
                        if (arguments.Count >= MaxFunctionArguments)
                        {
                            error = $"Function '{name}' exceeds the maximum of {MaxFunctionArguments} arguments.";
                            return false;
                        }

                        if (!TryParseConcat(out var argument, out error)) return false;
                        arguments.Add(argument);
                        if (_current.Kind != TokenKind.Comma) break;
                        Advance();
                    } while (true);
                }

                if (!Expect(TokenKind.RightParen, out error)) return false;
                return TryApplyFunction(name, arguments, out value, out error);
            }

            if (name.Equals("NULL", StringComparison.OrdinalIgnoreCase))
            {
                value = null;
                return true;
            }
            if (name.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }
            if (name.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }

            // Record the identifier before lookup so validation can reject hidden sources.
            _sourceFields.Add(name);
            value = _attributes.TryGetValue(name, out var attribute) ? attribute : null;
            return true;
        }

        private bool TryApplyFunction(string name, List<object?> arguments, out object? value, out string? error)
        {
            value = null;
            error = null;
            var isTextFunction = name.Equals("UPPER", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("LOWER", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("TRIM", StringComparison.OrdinalIgnoreCase);
            var isLengthFunction = name.Equals("LENGTH", StringComparison.OrdinalIgnoreCase);
            var isCoalesceFunction = name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase) ||
                                     name.Equals("NVL", StringComparison.OrdinalIgnoreCase);
            var isConcatFunction = name.Equals("CONCAT", StringComparison.OrdinalIgnoreCase);

            // SQL semantics: UPPER/LOWER/TRIM/LENGTH of NULL is NULL, so a partially populated
            // source field leaves those rows NULL instead of failing the whole calculate.
            if ((isTextFunction || isLengthFunction) &&
                arguments.Count == 1 && arguments[0] is null)
            {
                return true;
            }

            if (isTextFunction)
            {
                var text = arguments.Count == 1
                    ? Convert.ToString(arguments[0], CultureInfo.InvariantCulture)
                    : null;
                if (text is null)
                {
                    error = $"{name} requires one text argument.";
                    return false;
                }
                value = name.Equals("UPPER", StringComparison.OrdinalIgnoreCase) ? text.ToUpperInvariant() :
                    name.Equals("LOWER", StringComparison.OrdinalIgnoreCase) ? text.ToLowerInvariant() : text.Trim();
                return true;
            }

            if (isLengthFunction)
            {
                var text = arguments.Count == 1
                    ? Convert.ToString(arguments[0], CultureInfo.InvariantCulture)
                    : null;
                if (text is null)
                {
                    error = "LENGTH requires one text argument.";
                    return false;
                }
                value = (long)text.Length;
                return true;
            }

            if (isCoalesceFunction)
            {
                if (arguments.Count < 2)
                {
                    error = $"{name} requires at least two arguments.";
                    return false;
                }
                value = arguments.FirstOrDefault(static argument => argument is not null);
                return true;
            }

            if (isConcatFunction)
            {
                var result = ApplyConcatFunction(arguments);
                value = result.Value;
                error = result.Error;
                return result.Succeeded;
            }

            error = $"Function '{name}' is not supported by calculate.";
            return false;
        }

        private bool TryApplyNumeric(TokenKind operation, object? left, object? right, out object? value, out string? error)
        {
            value = null;
            error = null;
            if (_validationOnly)
            {
                value = null;
                return true;
            }

            decimal leftNumber = 0;
            decimal rightNumber = 0;
            if ((left is not null && !TryGetDecimal(left, out leftNumber)) ||
                (right is not null && !TryGetDecimal(right, out rightNumber)))
            {
                error = "Arithmetic operators require numeric values.";
                return false;
            }

            if (left is null || right is null)
            {
                return true;
            }

            if ((operation == TokenKind.Slash || operation == TokenKind.Percent) && rightNumber == 0)
            {
                error = "Division by zero is not allowed.";
                return false;
            }

            var result = ComputeWithinRange(operation, leftNumber, rightNumber);
            if (!result.HasValue)
            {
                error = "Arithmetic result is outside the supported numeric range.";
                return false;
            }

            value = result.Value;
            return true;
        }

        private static bool TryGetDecimal(object? value, out decimal number)
        {
            number = 0;
            return value is not null && decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out number);
        }

        private bool Expect(TokenKind kind, out string? error)
        {
            if (_current.Kind == kind)
            {
                Advance();
                error = null;
                return true;
            }
            error = $"Expected {kind} in expression '{_expression.Trim()}'.";
            return false;
        }

        private void Advance() => _current = NextToken();

        private Token NextToken()
        {
            while (_position < _expression.Length && char.IsWhiteSpace(_expression[_position])) _position++;
            if (_position >= _expression.Length) return new(TokenKind.End, null);
            var character = _expression[_position++];
            if (char.IsDigit(character) || character == '.')
            {
                var start = _position - 1;
                while (_position < _expression.Length && (char.IsDigit(_expression[_position]) || _expression[_position] == '.')) _position++;
                var raw = _expression[start.._position];
                return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                    ? new(TokenKind.Number, number)
                    : new(TokenKind.Invalid, raw);
            }
            if (char.IsLetter(character) || character == '_')
            {
                var start = _position - 1;
                while (_position < _expression.Length && (char.IsLetterOrDigit(_expression[_position]) || _expression[_position] == '_')) _position++;
                return new(TokenKind.Identifier, _expression[start.._position]);
            }
            if (character == '\'')
            {
                var builder = new System.Text.StringBuilder();
                while (_position < _expression.Length)
                {
                    var next = _expression[_position++];
                    if (next == '\'' && _position < _expression.Length && _expression[_position] == '\'')
                    {
                        builder.Append('\'');
                        _position++;
                    }
                    else if (next == '\'')
                    {
                        return new(TokenKind.String, builder.ToString());
                    }
                    else builder.Append(next);
                }
                return new(TokenKind.Invalid, builder.ToString());
            }

            return character switch
            {
                '+' => new(TokenKind.Plus, null),
                '-' => new(TokenKind.Minus, null),
                '*' => new(TokenKind.Star, null),
                '/' => new(TokenKind.Slash, null),
                '%' => new(TokenKind.Percent, null),
                '(' => new(TokenKind.LeftParen, null),
                ')' => new(TokenKind.RightParen, null),
                ',' => new(TokenKind.Comma, null),
                '|' when _position < _expression.Length && _expression[_position] == '|' => ConsumeConcat(),
                _ => new(TokenKind.Invalid, character.ToString())
            };
        }

        private Token ConsumeConcat()
        {
            _position++;
            return new(TokenKind.Concat, null);
        }

        private enum TokenKind { End, Invalid, Identifier, Number, String, Plus, Minus, Star, Slash, Percent, Concat, LeftParen, RightParen, Comma }
        private readonly record struct Token(TokenKind Kind, object? Value);
    }

    private static async Task<IResult> HandleValidateSql(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.validateSQL");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // validateSQL is GET or POST. Merge query and (for POST) form/body values so the
        // GSR parameters can arrive via either transport.
        IReadOnlyDictionary<string, StringValues> values = ToCaseInsensitiveDictionary(context.Request.Query);
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
            }

            var mergedValues = ToCaseInsensitiveDictionary(context.Request.Query);
            foreach (var pair in bodyValues)
            {
                mergedValues[pair.Key] = pair.Value;
            }

            values = mergedValues;
        }

        // the GSR validateSQL uses the `sql` parameter. We tolerate the legacy `where` alias
        // for backward compatibility.
        var sqlExpression = GetValueString(values, "sql");
        if (string.IsNullOrWhiteSpace(sqlExpression))
        {
            sqlExpression = GetValueString(values, "where");
        }

        if (string.IsNullOrWhiteSpace(sqlExpression))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "sql parameter is required");
        }

        // sqlType is optional and overloaded across two distinct GSR concepts:
        //   * a SQL-dialect selector (standard|native) or omitted, validated as a where clause;
        //   * the canonical validateSQL clause-type enum the real GSR clients send
        //     (esriSQLTypeWhere/OrderBy/Expression) plus its short forms (where/orderBy/
        //     expression) and the GSR API for Python's `statement` alias.
        var sqlType = GetValueString(values, "sqlType");
        var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();

        var clauseType = "where";
        if (!string.IsNullOrWhiteSpace(sqlType) && !IsSqlDialectType(sqlType))
        {
            clauseType = NormalizeServiceSqlType(sqlType);
            if (!IsSupportedServiceSqlType(clauseType))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid sqlType parameter",
                    ["sqlType must be a SQL dialect ('standard'/'native') or a clause type ('where'/'orderBy'/'expression', or the canonical 'esriSQLType*' enum)."]);
            }
        }

        var (isValid, validationError) = ValidateServiceSql(
            filterService,
            sqlExpression,
            clauseType,
            await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false));
        var response = new ValidateSqlResponse
        {
            IsValidSql = isValid,
            ValidationError = isValid ? null : validationError
        };
        return Results.Json(response, FeatureServerJsonContext.Default.ValidateSqlResponse, contentType: "application/json");
    }

    private static bool IsSqlDialectType(string sqlType)
        => string.Equals(sqlType, "standard", StringComparison.OrdinalIgnoreCase)
           || string.Equals(sqlType, "native", StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> HandleServiceValidateSql(
        string serviceId,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.validateSQL.service");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!serviceValidationResult.IsValid)
        {
            return serviceValidationResult.ErrorResult!;
        }

        var service = serviceValidationResult.Service!;
        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var queryValues = ToCaseInsensitiveDictionary(context.Request.Query);
        if (!TryResolveRequestedServiceLayersV2(new(service, snapshot, context, queryValues), out var selectedLayers, out _, out var selectionError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [selectionError ?? "Invalid layer selection."]);
        }

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            selectedLayers.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Query,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(selectedLayers.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        var accessibleLayers = FilterAccessibleLayersV2(access, snapshot, selectedLayers);
        if (accessibleLayers.Length == 0)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Service '{service.EffectivePublicName}' has no accessible layers to validate SQL against.");
        }

        // validateSQL is GET or POST. Merge query and (for POST) form/body values so the
        // GSR parameters can arrive via either transport.
        IReadOnlyDictionary<string, StringValues> values = queryValues;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
            }

            var mergedValues = ToCaseInsensitiveDictionary(context.Request.Query);
            foreach (var pair in bodyValues)
            {
                mergedValues[pair.Key] = pair.Value;
            }

            values = mergedValues;
        }

        var sqlExpression = GetValueString(values, "sql");
        if (string.IsNullOrWhiteSpace(sqlExpression))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "sql parameter is required");
        }

        // the GSR service-level sqlType is one of where|orderBy|expression. It defaults to
        // `where` when omitted, matching the most common GSR client usage. Real GSR
        // clients send the canonical enum (esriSQLTypeWhere/OrderBy/Expression), so map those
        // to the short forms while still accepting the short forms directly.
        var sqlType = GetValueString(values, "sqlType");
        sqlType = string.IsNullOrWhiteSpace(sqlType) ? "where" : NormalizeServiceSqlType(sqlType);

        if (!IsSupportedServiceSqlType(sqlType))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid sqlType parameter",
                ["sqlType must be 'where', 'orderBy', or 'expression'."]);
        }

        // Validate against a representative accessible layer of the service.
        var representativeResource = await HideMaskedFieldsAsync(
            context, accessibleLayers[0].Resource, cancellationToken).ConfigureAwait(false);
        var (isValid, validationError) = ValidateServiceSql(
            context.RequestServices.GetRequiredService<IFilterExpressionService>(),
            sqlExpression,
            sqlType,
            representativeResource);

        var response = new ValidateSqlResponse
        {
            IsValidSql = isValid,
            ValidationError = isValid ? null : validationError
        };
        return Results.Json(response, FeatureServerJsonContext.Default.ValidateSqlResponse, contentType: "application/json");
    }

    private static bool IsSupportedServiceSqlType(string sqlType)
        => string.Equals(sqlType, "where", StringComparison.OrdinalIgnoreCase)
           || string.Equals(sqlType, "orderBy", StringComparison.OrdinalIgnoreCase)
           || string.Equals(sqlType, "expression", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeServiceSqlType(string sqlType)
    {
        if (string.Equals(sqlType, "esriSQLTypeWhere", StringComparison.OrdinalIgnoreCase))
        {
            return "where";
        }

        if (string.Equals(sqlType, "esriSQLTypeOrderBy", StringComparison.OrdinalIgnoreCase))
        {
            return "orderBy";
        }

        if (string.Equals(sqlType, "esriSQLTypeExpression", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sqlType, "statement", StringComparison.OrdinalIgnoreCase))
        {
            return "expression";
        }

        return sqlType;
    }

    private static (bool IsValid, string? Error) ValidateServiceSql(
        IFilterExpressionService filterService,
        string sqlExpression,
        string sqlType,
        MetadataV2Object resource)
    {
        if (string.Equals(sqlType, "orderBy", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                CallerOrderByFields.ParseCallerOrderBy(sqlExpression, resource);
                return (true, null);
            }
            catch (InvalidOperationException ex)
            {
                return (false, ex.Message);
            }
        }

        // where + expression both validate as GSR SQL filter expressions, but only a where has to be a condition. Parse for
        // syntax, then translate against the layer schema so unknown fields / type
        // mismatches are reported as invalid rather than passing a syntactic-only check.
        var parseResult = string.Equals(sqlType, "where", StringComparison.OrdinalIgnoreCase)
            ? GeoServicesWhereClause.Parse(filterService, resource, sqlExpression)
            : filterService.Parse(FilterLanguage.GeoServicesSql, sqlExpression);
        if (!parseResult.IsSuccess)
        {
            return (false, parseResult.ErrorMessage ?? "Invalid SQL syntax.");
        }

        if (parseResult.Expression != null)
        {
            // A hidden field validates like an undeclared one, so validateSQL is no existence probe.
            var translationResult = filterService.Translate(parseResult.Expression, resource.WithoutHiddenSchemaFields());
            if (!translationResult.IsSuccess)
            {
                return (false, translationResult.ErrorMessage ?? "Invalid SQL expression for the service schema.");
            }
        }

        return (true, null);
    }

    private static (GeoServicesFeature[]? Features, IResult? Error) TryParseEditsArray(
        IReadOnlyDictionary<string, Microsoft.Extensions.Primitives.StringValues> values,
        HttpContext context)
    {
        var edits = GetValueString(values, "edits");
        if (string.IsNullOrWhiteSpace(edits))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "edits parameter is required"));
        }

        GeoServicesFeature[]? features;
        try
        {
            features = JsonSerializer.Deserialize(edits, FeatureServerJsonContext.Default.GeoServicesFeatureArray);
        }
        catch (JsonException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid edits parameter",
                ["edits must be a valid JSON array of features."]));
        }

        return (features, null);
    }
}
