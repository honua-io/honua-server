// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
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
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const string InvalidServiceApplyEditsJsonMessage = "Request body contains invalid JSON.";

    private const int FilteredDeleteMaxAttempts = 5;

    private static readonly FrozenSet<string> DeleteFeaturesAllowedBodyParameters =
        AllowedQueryParameters.DeleteFeatures
            .Concat(AllowedQueryParameters.ApplyEdits)
            .Append("deletes")
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static async Task<IResult> HandleApplyEdits(
        string serviceId,
        int layerId,
        HttpContext context,
        [FromServices] IOptions<LimitsOptions> limitsOptions)
    {
        var entitlementGate = RequireFeatureServerEditsEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var authorizationError = await RequireLayerWriteAccessBeforeBodyAsync(serviceId, layerId, context, cancellationToken);
        if (authorizationError != null)
        {
            return authorizationError;
        }

        var (request, readError, errorResult) = await TryReadApplyEditsRequestAsync(context.Request, cancellationToken);
        if (request == null)
        {
            if (errorResult != null)
            {
                return errorResult;
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid applyEdits request",
                [readError ?? "Invalid request body."]);
        }

        return await ExecuteEditsRequestAsync(
            serviceId,
            layerId,
            context,
            limitsOptions.Value.Edits,
            request,
            "applyEdits");
    }

    private static async Task<IResult> HandleAddFeatures(
        string serviceId,
        int layerId,
        HttpContext context,
        [FromServices] IOptions<LimitsOptions> limitsOptions)
    {
        var entitlementGate = RequireFeatureServerEditsEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        // addFeatures authorizes as Insert (BH3-001/BH3-014).
        var authorizationError = await RequireLayerWriteAccessBeforeBodyAsync(serviceId, layerId, context, cancellationToken, AuthorizationOperation.Insert);
        if (authorizationError != null)
        {
            return authorizationError;
        }

        var (request, readError, errorResult) = await TryReadFeatureArrayRequestAsync(
            context.Request,
            primaryKey: "features",
            fallbackKey: "adds",
            assignToAdds: true,
            cancellationToken);
        if (request == null)
        {
            if (errorResult != null)
            {
                return errorResult;
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid addFeatures request",
                [readError ?? "Invalid request body."]);
        }

        if (request.Adds == null || request.Adds.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid addFeatures request",
                ["features parameter is required"]);
        }

        // Standalone endpoints default to rollbackOnFailure=true per GSR spec
        ApplyStandaloneEditDefaults(request);

        return await ExecuteEditsRequestAsync(
            serviceId,
            layerId,
            context,
            limitsOptions.Value.Edits,
            request,
            "addFeatures");
    }

    private static async Task<IResult> HandleUpdateFeatures(
        string serviceId,
        int layerId,
        HttpContext context,
        [FromServices] IOptions<LimitsOptions> limitsOptions)
    {
        var entitlementGate = RequireFeatureServerEditsEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        // updateFeatures authorizes as Update (BH3-001/BH3-014).
        var authorizationError = await RequireLayerWriteAccessBeforeBodyAsync(serviceId, layerId, context, cancellationToken, AuthorizationOperation.Update);
        if (authorizationError != null)
        {
            return authorizationError;
        }

        var (request, readError, errorResult) = await TryReadFeatureArrayRequestAsync(
            context.Request,
            primaryKey: "features",
            fallbackKey: "updates",
            assignToAdds: false,
            cancellationToken);
        if (request == null)
        {
            if (errorResult != null)
            {
                return errorResult;
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid updateFeatures request",
                [readError ?? "Invalid request body."]);
        }

        if (request.Updates == null || request.Updates.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid updateFeatures request",
                ["features parameter is required"]);
        }

        // Standalone endpoints default to rollbackOnFailure=true per GSR spec
        ApplyStandaloneEditDefaults(request);

        return await ExecuteEditsRequestAsync(
            serviceId,
            layerId,
            context,
            limitsOptions.Value.Edits,
            request,
            "updateFeatures");
    }

    private static async Task<IResult> HandleDeleteFeatures(
        string serviceId,
        int layerId,
        HttpContext context,
        [FromServices] IOptions<LimitsOptions> limitsOptions)
    {
        var entitlementGate = RequireFeatureServerEditsEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.DeleteFeatures, out var parameterError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parameterError ?? "Invalid query parameter."]);
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var authorizationError = await RequireLayerWriteAccessBeforeBodyAsync(serviceId, layerId, context, cancellationToken, AuthorizationOperation.Delete);
        if (authorizationError != null)
        {
            return authorizationError;
        }

        var (request, bodyFilterValues, readError, errorResult) = await TryReadDeleteFeaturesRequestAsync(
            context.Request, queryValidator, cancellationToken);
        if (request == null)
        {
            if (errorResult != null)
            {
                return errorResult;
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid deleteFeatures request",
                [readError ?? "Invalid request body."]);
        }

        if (!TryApplyEditOptionsFromQuery(request, context.Request.Query, out var queryError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid deleteFeatures request",
                [queryError ?? "Invalid query parameters."]);
        }

        if (!TryApplyDeleteIdsFromQuery(request, context.Request.Query, out queryError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid deleteFeatures request",
                [queryError ?? "Invalid query parameters."]);
        }

        // where/geometry may arrive in the query string OR the request body (GSR clients commonly
        // POST them form-encoded), so resolve against a merged value map with the query string
        // taking precedence over the body for any overlapping key.
        var filterValues = MergeDeleteFilterValues(bodyFilterValues, context.Request.Query);
        var filter = DeleteFilter.From(filterValues, request);
        if (filter.Error is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid deleteFeatures request", [filter.Error]);
        }

        if (HasDeleteFilterCriteria(filterValues))
        {
            return await HandleFilteredDeleteFeaturesAsync(
                serviceId,
                layerId,
                context,
                request,
                filter,
                filterValues,
                limitsOptions.Value.Edits,
                cancellationToken).ConfigureAwait(false);
        }

        if (request.Deletes == null || request.Deletes.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid deleteFeatures request",
                ["objectIds, where, or geometry parameter is required"]);
        }

        // Standalone endpoints default to rollbackOnFailure=true per GSR spec
        ApplyStandaloneEditDefaults(request);

        return await ExecuteDeleteRequestAsync(
            context,
            new DeleteFeaturesCall
            {
                ServiceId = serviceId,
                LayerId = layerId,
                Request = request,
                EditLimits = limitsOptions.Value.Edits,
                IdsFromFilter = false,
                FilterFingerprint = null,
            });
    }

    private static bool HasDeleteFilterCriteria(IReadOnlyDictionary<string, StringValues> values)
        => !string.IsNullOrWhiteSpace(GetValueString(values, "where"))
            || !string.IsNullOrWhiteSpace(GetValueString(values, "geometry"));

    private static async Task<IResult> HandleFilteredDeleteFeaturesAsync(
        string serviceId,
        int layerId,
        HttpContext context,
        ApplyEditsRequest request,
        DeleteFilter filter,
        IReadOnlyDictionary<string, StringValues> filterValues,
        EditLimits editLimits,
        CancellationToken cancellationToken)
    {
        if (!TryValidateOutputFormat(request.F, JsonOnlyFormats, out var normalizedFormat, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid deleteFeatures request",
                [formatError ?? "Output format is not supported."]);
        }

        request.F = normalizedFormat;

        var unsupportedControlError = CreateUnsupportedEditControlError(context, request);
        if (unsupportedControlError is not null)
        {
            return unsupportedControlError;
        }

        if (!ApplyEditsIdempotency.TryResolveKey(context, out var idempotencyKey, out var idempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, idempotencyError!);
        }

        var (prepared, prepareError) = await TryPrepareFilteredDeleteQueryAsync(
            serviceId, layerId, context, filter, request.GdbVersion, EffectiveLimits.For(context.RequestServices), cancellationToken).ConfigureAwait(false);
        if (prepareError is not null)
        {
            return prepareError;
        }

        IApplyEditsIdempotencyStore? idempotencyStore = null;
        ApplyEditsIdempotencyScope? heldReservation = null;
        string? heldReservationToken = null;
        EditReceipt? receipt = null;
        if (idempotencyKey is not null)
        {
            if (IdempotencyCaller.Resolve(context) is not { } caller)
            {
                return StandardErrorHelpers.CreateBadRequest(context, IdempotencyCaller.UnbindableCallerMessage);
            }

            idempotencyStore = context.RequestServices.GetRequiredService<IApplyEditsIdempotencyStore>();
            var filterFingerprint = ApplyEditsRequestFingerprint.Of("deleteFeatures", filterValues, request);
            var idempotencyScope = new ApplyEditsIdempotencyScope(
                serviceId,
                layerId,
                caller,
                new ApplyEditsRequestIdentity(idempotencyKey, filterFingerprint));

            var replay = await idempotencyStore.TryGetAsync(idempotencyScope, cancellationToken).ConfigureAwait(false);
            if (replay is not null && !replay.IsFor(idempotencyScope))
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ReusedKeyConflictMessage);
            }

            if (replay is { } recorded)
            {
                return StampEditMoment(
                    context,
                    request,
                    Results.Json(recorded.Response, FeatureServerJsonContext.Default.ApplyEditsResponse, contentType: "application/json"));
            }

            var reservationToken = await idempotencyStore.TryReserveAsync(idempotencyScope, cancellationToken).ConfigureAwait(false);
            if (reservationToken is null)
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
            }

            heldReservation = idempotencyScope;
            heldReservationToken = reservationToken;
            receipt = EditReceipt.ForApplyEdits(idempotencyStore.ClaimReceipt(idempotencyScope, reservationToken));
        }

        var reservationState = new FilteredDeleteReservationState();
        try
        {
            var run = await RunFilteredDeleteWithRetriesAsync(
                context,
                new FilteredDeleteRun(serviceId, layerId, request, prepared!, editLimits, receipt, reservationState),
                cancellationToken).ConfigureAwait(false);

            if (idempotencyStore is not null &&
                heldReservation is { } recordScope &&
                heldReservationToken is { } recordToken &&
                run.CommittedResponse is { } committedResponse)
            {
                reservationState.MayHaveCommitted = true;
                await idempotencyStore.SetAsync(recordScope, recordToken, committedResponse, CancellationToken.None).ConfigureAwait(false);
            }

            return StampEditMoment(context, request, run.Result);
        }
        finally
        {
            if (idempotencyStore is not null &&
                heldReservation is { } releaseScope &&
                heldReservationToken is { } releaseToken &&
                !reservationState.MayHaveCommitted)
            {
                await idempotencyStore.ReleaseAsync(releaseScope, releaseToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class FilteredDeleteReservationState
    {
        public bool MayHaveCommitted { get; set; }
    }

    private sealed record FilteredDeleteRun(
        string ServiceId,
        int LayerId,
        ApplyEditsRequest Request,
        PreparedFilteredDeleteQuery Prepared,
        EditLimits EditLimits,
        EditReceipt? Receipt,
        FilteredDeleteReservationState ReservationState);

    private readonly record struct FilteredDeleteRunOutcome(
        IResult Result,
        ApplyEditsResponse? CommittedResponse = null);

    private static async Task<FilteredDeleteRunOutcome> RunFilteredDeleteWithRetriesAsync(
        HttpContext context,
        FilteredDeleteRun run,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var queryResult = await run.Prepared.FindMatchesAsync(cancellationToken).ConfigureAwait(false);
            if (queryResult.HasMoreResults)
            {
                var tooManyError = StandardErrorHelpers.CreateBadRequest(
                    context,
                    "deleteFeatures filter matched more features than the configured query limit.",
                    ["Narrow the where or geometry filter, or delete by explicit objectIds."]);
                return new FilteredDeleteRunOutcome(tooManyError);
            }

            if (queryResult.Items.Length == 0)
            {
                var emptyResponse = CreateEmptyDeleteResponse(context);
                return new FilteredDeleteRunOutcome(
                    Results.Json(emptyResponse, FeatureServerJsonContext.Default.ApplyEditsResponse, contentType: "application/json"),
                    CommittedResponse: emptyResponse);
            }

            var (ids, preconditions) = BuildFilteredDeleteTargets(queryResult.Items, run.Prepared);
            run.Request.Deletes = ids;
            run.Request.Preconditions = preconditions;
            ApplyStandaloneEditDefaults(run.Request);

            run.ReservationState.MayHaveCommitted = true;
            var outcome = await ExecuteFilteredDeleteAttemptAsync(
                context,
                new FilteredDeleteAttempt(run.ServiceId, run.LayerId, run.Request, run.EditLimits, run.Receipt, !run.Prepared.Versioned),
                cancellationToken).ConfigureAwait(false);
            run.ReservationState.MayHaveCommitted = outcome.MayHaveCommitted;
            if (!outcome.Conflicted)
            {
                var committed = outcome.Result is Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse> { Value: { } response } &&
                    HasCommittedEditResult(response)
                    ? response
                    : null;
                return new FilteredDeleteRunOutcome(outcome.Result, committed);
            }

            if (attempt >= FilteredDeleteMaxAttempts)
            {
                var conflict = StandardErrorHelpers.CreateConflict(
                    context,
                    "Features matching the deleteFeatures filter kept changing during the delete. Retry the request.");
                return new FilteredDeleteRunOutcome(conflict);
            }
        }
    }

    private static ApplyEditsResponse CreateEmptyDeleteResponse(HttpContext context)
        => new()
        {
            AddResults = [],
            UpdateResults = [],
            DeleteResults = [],
            Success = true,
            EditMoment = ResolveEditMoment(context)
        };

    private sealed record FilteredDeleteAttempt(
        string ServiceId,
        int LayerId,
        ApplyEditsRequest Request,
        EditLimits EditLimits,
        EditReceipt? Receipt,
        bool EnforceStateTokens);

    private readonly record struct FilteredDeleteAttemptOutcome(
        IResult Result,
        bool Conflicted,
        bool MayHaveCommitted);

    private static (object[] Ids, ImmutableArray<FeatureEditPrecondition> Preconditions) BuildFilteredDeleteTargets(
        ImmutableArray<Feature> items,
        PreparedFilteredDeleteQuery prepared)
    {
        var ids = new object[items.Length];
        var preconditions = prepared.Versioned
            ? null
            : ImmutableArray.CreateBuilder<FeatureEditPrecondition>(items.Length);

        for (var i = 0; i < items.Length; i++)
        {
            var feature = items[i];
            var objectIdValue = GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(feature, prepared.ObjectIdFieldName);
            ids[i] = objectIdValue;
            if (preconditions is not null)
            {
                preconditions.Add(new FeatureEditPrecondition
                {
                    ObjectId = FeatureServerValueParser.TryConvertToLong(objectIdValue, out var publicObjectId)
                        ? publicObjectId
                        : feature.Id,
                    ExpectedStateToken = FeatureStateToken.FromReadSnapshot(feature)
                });
            }
        }

        return (ids, preconditions is null ? default : preconditions.MoveToImmutable());
    }

    private static async Task<FilteredDeleteAttemptOutcome> ExecuteFilteredDeleteAttemptAsync(
        HttpContext context,
        FilteredDeleteAttempt attempt,
        CancellationToken cancellationToken)
    {
        IResult result;
        if (attempt.Request.Deletes!.Length > DeleteBatchSize(attempt.EditLimits))
        {
            var call = new DeleteFeaturesCall
            {
                ServiceId = attempt.ServiceId,
                LayerId = attempt.LayerId,
                Request = attempt.Request,
                EditLimits = attempt.EditLimits,
                IdsFromFilter = true,
            };
            result = await DeleteInSharedBatchesAsync(context, call, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var editsHandler = ResolveEditsHandler(context);
            result = await editsHandler.HandleApplyEditsAsync(
                attempt.ServiceId,
                attempt.LayerId,
                attempt.Request,
                attempt.EditLimits,
                new ApplyEditsIdempotencyChoice(null) { WriteOutcome = new EditWriteOutcome { Receipt = attempt.Receipt } },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (result is Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse> { Value: { } response })
        {
            var mayHaveCommitted = HasCommittedEditResult(response) || HasCommitOutcomeUnknown(response);
            var conflicted = attempt.EnforceStateTokens &&
                !response.Success &&
                !mayHaveCommitted &&
                response.DeleteResults?.Any(static r => IsCandidateChanged(r.Error?.Code)) == true;
            return new FilteredDeleteAttemptOutcome(result, conflicted, mayHaveCommitted);
        }

        var statusCode = ResolveLayerResultStatusCode(result);
        return new FilteredDeleteAttemptOutcome(result, Conflicted: false, MayHaveCommitted: statusCode is not (>= 400 and < 500));
    }

    private static Dictionary<string, StringValues> MergeDeleteFilterValues(
        IReadOnlyDictionary<string, StringValues>? bodyValues,
        IQueryCollection query)
    {
        var merged = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        if (bodyValues != null)
        {
            foreach (var (key, value) in bodyValues)
            {
                merged[key] = value;
            }
        }

        foreach (var (key, value) in query)
        {
            if (!StringValues.IsNullOrEmpty(value))
            {
                merged[key] = value;
            }
        }

        return merged;
    }

    private sealed record PreparedFilteredDeleteQuery(
        IFeatureReader Reader,
        int StorageLayerId,
        FeatureQuery Query,
        string ObjectIdFieldName,
        bool Versioned)
    {
        internal required MetadataV2Layer Publication { get; init; }

        internal async Task<QueryResult<Feature>> FindMatchesAsync(CancellationToken cancellationToken)
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(Publication);
            return await Reader.QueryAsync(StorageLayerId, Query, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<(PreparedFilteredDeleteQuery? Prepared, IResult? Error)> TryPrepareFilteredDeleteQueryAsync(
        string serviceId,
        int layerId,
        HttpContext context,
        DeleteFilter filter,
        string? gdbVersion,
        LimitsOptions limits,
        CancellationToken cancellationToken)
    {
        var values = filter.Values;
        var whereClause = GetValueString(values, "where");
        var geometry = GetValueString(values, "geometry");
        var geometryType = GetValueString(values, "geometryType");
        var spatialRel = GetValueString(values, "spatialRel");
        var inSr = GetValueString(values, "inSR");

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
            return (null, validationResult.ErrorResult!);
        }

        var service = validationResult.Service!;
        var publication = validationResult.Publication!;
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Delete, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return (null, accessError);
        }

        // Per-operation authorization (BH3-001/BH3-014): resolving delete ids is part of a delete.
        var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            resource,
            service,
            AuthorizationOperation.Delete,
            cancellationToken);
        if (rbacError != null)
        {
            return (null, rbacError);
        }

        // Resolve gdbVersion before querying so where/geometry filters execute against the
        // target branch version (never DEFAULT) and invalid/unauthorized versions fail even
        // when 0 rows match.
        var (versionContext, versionError) = await FeatureServerVersioning.ResolveEditVersionAsync(
            context, gdbVersion, cancellationToken).ConfigureAwait(false);
        if (versionError != null)
        {
            return (null, versionError);
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = ResolveFeatureServerStorageLayerIdV2(snapshot, publication, resource);
        if (storageLayerId is null)
        {
            return (null, StandardErrorHelpers.CreateNotFound(context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer."));
        }

        var (featureReader, isExternalSource, sourceError) = await ResolveDeleteReaderAsync(
            context, new PublicationEditTarget(snapshot, service, publication), cancellationToken).ConfigureAwait(false);
        if (sourceError != null)
        {
            return (null, sourceError);
        }

        var versioned = versionContext is { IsDefault: false };
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var query = new FeatureQuery
        {
            Where = whereClause,
            Limit = limits.Query.MaxRecordCount,
            SpatialReferenceSrid = resource.ReadSrid(),
            OutFields = versioned ? [objectIdFieldName] : null,
            VersionContext = versioned ? versionContext : null,
            IncludeReadStateToken = !versioned
        };

        if (!string.IsNullOrWhiteSpace(geometry))
        {
            if (!GeoServicesGeometryParser.TryParseGeoServicesGeometry(
                geometry, geometryType, out var parsedGeometry, out var geoError))
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid geometry parameter",
                    [geoError ?? "Geometry parameter is invalid."]));
            }

            if (parsedGeometry != null)
            {
                var queryServices = context.RequestServices.GetRequiredService<IFeatureServerQueryServices>();
                var inputSrid = await queryServices.ResolveSridAsync(
                    inSr, parsedGeometry.SpatialReference, cancellationToken);
                if (!inputSrid.HasValue)
                {
                    if (!string.IsNullOrWhiteSpace(inSr) || parsedGeometry.SpatialReference is not null)
                    {
                        return (null, StandardErrorHelpers.CreateBadRequest(context,
                            "Invalid input spatial reference",
                            ["Spatial reference must specify a valid wkid or latestWkid."]));
                    }

                    inputSrid = resource.ReadSrid();
                }

                var deleteQueryParams = new QueryParameters
                {
                    Geometry = geometry,
                    GeometryType = geometryType,
                    SpatialRel = spatialRel,
                    InSr = inSr
                };
                var spatialFilter = GeoServicesSpatialFilterBuilder.BuildSpatialFilter(
                    deleteQueryParams,
                    parsedGeometry,
                    inputSrid,
                    limits.Geometry.MaxVerticesPerGeometry);
                query = query with { SpatialFilter = spatialFilter };
            }
        }

        var visibleResource = await GeoServicesWithheldFields.HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
        var narrowed = filter.Narrow(context, visibleResource, query);
        if (narrowed.Error != null)
        {
            return (null, narrowed.Error);
        }

        var queryToRun = isExternalSource && narrowed.Query.SqlFilter is not null
            ? narrowed.Query with { Where = null, SqlFilter = null, EnforcedSqlFilter = narrowed.Query.SqlFilter }
            : narrowed.Query;

        return (new PreparedFilteredDeleteQuery(featureReader!, storageLayerId.Value, queryToRun, objectIdFieldName, versioned) { Publication = publication }, null);
    }

    private static async Task<(IFeatureReader? Reader, bool IsExternalSource, IResult? Error)> ResolveDeleteReaderAsync(
        HttpContext context,
        PublicationEditTarget target,
        CancellationToken cancellationToken)
    {
        if (ManagedWriteStorage.SourceTableOf(target.Snapshot, target.Publication) is null)
        {
            return (context.RequestServices.GetRequiredService<IFeatureReader>(), false, null);
        }

        var source = await target.ResolveSourceAsync(context, cancellationToken).ConfigureAwait(false);
        return source is null
            ? (null, true, PublicationEditStore.Refusal(context))
            : (source.Reader, true, null);
    }

    private static async Task<IResult> ExecuteDeleteRequestAsync(HttpContext context, DeleteFeaturesCall call)
    {
        var request = call.Request;
        if (!TryValidateOutputFormat(request.F, JsonOnlyFormats, out var normalizedFormat, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid deleteFeatures request",
                [formatError ?? "Output format is not supported."]);
        }

        request.F = normalizedFormat;

        var unsupportedControlError = CreateUnsupportedEditControlError(context, request);
        if (unsupportedControlError is not null)
        {
            return unsupportedControlError;
        }

        // gdbVersion is resolved to a branch VersionContext inside the edits handler (ADR-0051):
        // absent/DEFAULT keeps the byte-identical non-versioned path; a named version is Pro-gated
        // and Postgres-only.

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        if (call.IdsFromFilter && request.Deletes!.Length > DeleteBatchSize(call.EditLimits))
        {
            return StampEditMoment(context, request, await DeleteInSharedBatchesAsync(context, call, cancellationToken).ConfigureAwait(false));
        }

        var editsHandler = ResolveEditsHandler(context);
        var result = await editsHandler.HandleApplyEditsAsync(
            call.ServiceId,
            call.LayerId,
            request,
            call.EditLimits,
            call.FilterFingerprint is { } filterFingerprint
                ? ApplyEditsIdempotency.ForDerivedEdits(context, () => filterFingerprint)
                : null,
            cancellationToken: cancellationToken);
        return StampEditMoment(context, request, result);
    }

    // The editing-entitlement check runs before resource validation and before the handler is resolved, so a license denial never builds that graph and a dependency failure cannot turn the 402 into a 500.
    private static IResult? RequireFeatureServerEditsEntitlement(HttpContext context)
        => LicenseGate.RequireEntitlement(context, FeatureCatalog.FeatureServerEditsKey, "FeatureServer editing");

    private static FeatureServerEditsHandler ResolveEditsHandler(HttpContext context)
        => context.RequestServices.GetRequiredService<FeatureServerEditsHandler>();

    private static async Task<IResult> HandleServiceApplyEdits(
        string serviceId,
        HttpContext context,
        [FromServices] IOptions<LimitsOptions> limitsOptions)
    {
        var entitlementGate = RequireFeatureServerEditsEntitlement(context);
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);

        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.ApplyEdits, out var parameterError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parameterError ?? "Invalid query parameter."]);
        }

        var authorizationError = await RequireServiceWriteAccessBeforeBodyAsync(serviceId, context, cancellationToken);
        if (authorizationError != null)
        {
            return authorizationError;
        }

        ServiceLayerEdits[]? layerEdits;
        IReadOnlyDictionary<string, StringValues>? bodyValues = null;
        try
        {
            var (request, readValues, readError, errorResult) = await TryReadServiceApplyEditsRequestAsync(context.Request, cancellationToken);
            if (errorResult != null)
            {
                return errorResult;
            }

            if (request == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid service applyEdits request",
                    [readError ?? "Request body must be a non-empty JSON array of layer edits."]);
            }

            layerEdits = request;
            bodyValues = readValues;
        }
        catch (JsonException)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid service applyEdits request",
                [InvalidServiceApplyEditsJsonMessage]);
        }

        if (layerEdits.Length == 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid service applyEdits request",
                ["Request body must be a non-empty JSON array of layer edits."]);
        }

        var editLimits = limitsOptions.Value.Edits;
        var maxLayers = MapLayerRequestLimit.Resolve(context.RequestServices);
        var limitError = ValidateServiceLayerEditsLimits(layerEdits, editLimits, maxLayers);
        if (limitError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid service applyEdits request",
                [limitError]);
        }

        // Validate the shared edit options (rollbackOnFailure / f / unsupported flags) once
        // from the query string before fanning out per layer. Coalescing edits that target the
        // same layer into a single per-layer batch is what makes rollbackOnFailure=true
        // atomic: the layer's own ApplyEditsAsync transaction then spans every add/update/delete
        // for that layer, so a failure in any one of them rolls back the rest. Without this the
        // handler applied each array element as a separate auto-committing batch, leaving a
        // successful add committed even when a later edit for the same layer failed.
        var sharedOptions = new ApplyEditsRequest();
        if (bodyValues is not null && !TryApplyEditOptionsFromValues(sharedOptions, bodyValues, out var bodyOptionsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid service applyEdits request",
                [bodyOptionsError ?? "Invalid form parameters."]);
        }

        if (!TryApplyEditOptionsFromQuery(sharedOptions, context.Request.Query, out var optionsError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid service applyEdits request",
                [optionsError ?? "Invalid query parameters."]);
        }

        if (!TryValidateOutputFormat(sharedOptions.F, JsonOnlyFormats, out var normalizedFormat, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid service applyEdits request",
                [formatError ?? "Output format is not supported."]);
        }

        sharedOptions.F = normalizedFormat;

        if (GeoServicesEditInputSpatialReference.Apply(layerEdits, sharedOptions.InSr) is { } inSrError)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid service applyEdits request",
                [inSrError]);
        }

        // Service-level callers are permitted to place the edit controls in each
        // layer object instead of the query string. Apply the first supplied value
        // consistently to every layer; conflicting values are rejected below rather
        // than silently dropping the body controls.
        var bodyOptions = layerEdits.Where(static entry => entry is not null).ToArray();
        var bodyRollback = bodyOptions.Select(static entry => entry.RollbackOnFailure).Where(static value => value.HasValue).Select(static value => value!.Value).Distinct().ToArray();
        var bodyGlobalIds = bodyOptions.Select(static entry => entry.UseGlobalIds).Where(static value => value.HasValue).Select(static value => value!.Value).Distinct().ToArray();
        var bodyEditMoment = bodyOptions.Select(static entry => entry.ReturnEditMoment).Where(static value => value.HasValue).Select(static value => value!.Value).Distinct().ToArray();
        if (bodyRollback.Length > 1 || bodyGlobalIds.Length > 1 || bodyEditMoment.Length > 1)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Conflicting service applyEdits options", ["Each layer must use the same rollbackOnFailure, useGlobalIds, and returnEditMoment values."]);
        }

        if (bodyRollback is [var rollback])
        {
            sharedOptions.RollbackOnFailure = rollback;
            sharedOptions.RollbackOnFailureExplicitlySet = true;
        }
        if (bodyGlobalIds is [var useGlobalIds])
        {
            sharedOptions.UseGlobalIds = useGlobalIds;
        }
        if (bodyEditMoment is [var returnEditMoment])
        {
            sharedOptions.ReturnEditMoment = returnEditMoment;
        }
        var bodyVersion = bodyOptions.Select(static entry => entry.GdbVersion).Where(static value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
        if (bodyVersion.Length > 1)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Conflicting service applyEdits options", ["Each layer must use the same gdbVersion value."]);
        }
        if (bodyVersion is [var gdbVersion])
        {
            sharedOptions.GdbVersion = gdbVersion;
        }

        if (sharedOptions.Attachments is { Length: > 0 } ||
            layerEdits.Any(static entry => HasServiceAttachmentPayload(entry.Attachments) ||
                                           HasServiceAttachmentPayload(entry.AssetMaps)))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "attachments and assetMaps edits are not supported",
                ["Service-level applyEdits does not accept attachment or assetMaps edits; submit them through the layer attachment endpoints."]);
        }

        if (layerEdits.Any(static entry => HasServiceAttachmentPayload(entry.Splits)))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "splits edits are not supported",
                ["Service-level applyEdits does not accept splits edits."]);
        }

        var unsupportedControlError = CreateUnsupportedEditControlError(context, sharedOptions);
        if (unsupportedControlError is not null)
        {
            return unsupportedControlError;
        }

        // gdbVersion (when present) flows to each per-layer ApplyEditsRequest below and is resolved
        // to a branch VersionContext inside the edits handler (ADR-0051). Absent/DEFAULT keeps
        // the byte-identical non-versioned path.

        // Group entries by layer id while preserving first-seen layer order so the response
        // emits one result entry per distinct layer (matching GSR), and merge their
        // adds/updates/deletes in O(N) so each layer is applied in a single transaction.
        var orderedLayers = CoalesceServiceLayerEdits(layerEdits);

        if (!ApplyEditsIdempotency.TryResolveKey(context, out var idempotencyKey, out var idempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, idempotencyError!);
        }

        IApplyEditsIdempotencyStore? idempotencyStore = null;
        ApplyEditsIdempotencyScope? heldReservation = null;
        EditReceiptClaim? claim = null;
        string? heldReservationToken = null;
        if (idempotencyKey is not null)
        {
            if (IdempotencyCaller.Resolve(context) is not { } caller)
            {
                return StandardErrorHelpers.CreateBadRequest(context, IdempotencyCaller.UnbindableCallerMessage);
            }

            idempotencyStore = context.RequestServices.GetRequiredService<IApplyEditsIdempotencyStore>();
            var serviceScope = new ApplyEditsIdempotencyScope(
                serviceId,
                ServiceEditsIdempotencyLayerId,
                caller,
                new ApplyEditsRequestIdentity(
                    ServiceEditsIdempotencyKey(idempotencyKey),
                    ApplyEditsRequestFingerprint.Of(sharedOptions, orderedLayers)));

            var replay = await idempotencyStore.TryGetServiceEditsAsync(serviceScope, cancellationToken).ConfigureAwait(false);
            if (replay is not null && !replay.IsFor(serviceScope))
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ReusedKeyConflictMessage);
            }

            if (replay is { } recorded)
            {
                return CreateServiceApplyEditsResult(recorded.Response, StatusCodes.Status200OK);
            }

            var reservationToken = await idempotencyStore.TryReserveAsync(serviceScope, cancellationToken).ConfigureAwait(false);
            if (reservationToken is null)
            {
                return StandardErrorHelpers.CreateConflict(context, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
            }

            claim = idempotencyStore.ClaimReceipt(serviceScope, reservationToken);
            heldReservation = serviceScope;
            heldReservationToken = reservationToken;
        }

        var editsHandler = ResolveEditsHandler(context);
        var mayHaveCommitted = false;
        try
        {
            if (sharedOptions.RollbackOnFailure && orderedLayers.Length > 1)
            {
                mayHaveCommitted = true;
                var outcome = await ApplyServiceEditsInSharedTransactionAsync(
                    new ServiceEditTransactionRequest
                    {
                        Context = context,
                        ServiceId = serviceId,
                        Layers = orderedLayers,
                        SharedOptions = sharedOptions,
                        EditLimits = editLimits,
                        EditsHandler = editsHandler,
                        Claim = claim
                    },
                    cancellationToken).ConfigureAwait(false);
                mayHaveCommitted = outcome.MayHaveCommitted;
                if (outcome.CommittedResults is { } committedResults &&
                    idempotencyStore is not null &&
                    heldReservation is { } recordScope &&
                    heldReservationToken is { } recordToken)
                {
                    await idempotencyStore.SetServiceEditsAsync(recordScope, recordToken, committedResults, CancellationToken.None).ConfigureAwait(false);
                }

                return outcome.Result;
            }

            var results = new ServiceLayerEditResult[orderedLayers.Length];
            var anyLayerCommitted = false;
            var anyLayerMayHaveCommitted = false;
            mayHaveCommitted = true;

            for (var i = 0; i < orderedLayers.Length; i++)
            {
                var entry = orderedLayers[i];
                var layerKey = LayerKeyOf(heldReservation);
                var layerResult = await editsHandler.HandleApplyEditsAsync(
                    serviceId,
                    entry.Id,
                    CreateLayerApplyEditsRequest(entry, sharedOptions),
                    editLimits,
                    layerKey,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (layerKey.WriteOutcome!.KeyConflict)
                {
                    mayHaveCommitted = false;
                    return layerResult;
                }

                // Extract the ApplyEditsResponse from the IResult
                if (layerResult is Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse> jsonResult)
                {
                    var response = jsonResult.Value;
                    if (response is not null)
                    {
                        var layerCommitted = HasCommittedEditResult(response);
                        var layerUnknown = HasCommitOutcomeUnknown(response);
                        anyLayerCommitted |= layerCommitted;
                        anyLayerMayHaveCommitted |= layerCommitted || layerUnknown;
                    }

                    // A real GSR FeatureServer always emits all three per-layer arrays
                    // (empty when the layer had no edits of that kind); the desktop scripting cursor
                    // raises KeyError without them. Coalesce nulls to empty arrays so the
                    // service-level response never omits updateResults/deleteResults.
                    results[i] = new ServiceLayerEditResult
                    {
                        Id = entry.Id,
                        AddResults = response?.AddResults ?? [],
                        UpdateResults = response?.UpdateResults ?? [],
                        DeleteResults = response?.DeleteResults ?? [],
                        EditMoment = sharedOptions.ReturnEditMoment ? response?.EditMoment ?? ResolveEditMoment(context) : null
                    };
                }
                else if (i == 0)
                {
                    var statusCode = ResolveLayerResultStatusCode(layerResult);
                    if (statusCode is >= 400 and < 500)
                    {
                        mayHaveCommitted = false;
                    }

                    // Nothing has been committed yet, so the protocol error (with its
                    // original status code) can be surfaced directly.
                    return layerResult;
                }
                else
                {
                    // Earlier layers' edits are already committed in their own
                    // transactions, so don't short-circuit with a bare error that
                    // discards their results. Record a per-layer failure entry instead
                    // (GSR per-layer result contract) so the response reflects exactly
                    // which edits were applied.
                    var statusCode = ResolveLayerResultStatusCode(layerResult);
                    if (statusCode is not (>= 400 and < 500))
                    {
                        anyLayerMayHaveCommitted = true;
                    }

                    var errorMessage = ResolveLayerResultErrorDescription(layerResult);
                    var description = !string.IsNullOrWhiteSpace(errorMessage)
                        ? errorMessage
                        : statusCode is { } code
                            ? $"Edits for layer {entry.Id} were not applied (HTTP {code})."
                            : $"Edits for layer {entry.Id} were not applied.";
                    results[i] = new ServiceLayerEditResult
                    {
                        Id = entry.Id,
                        AddResults = BuildAddFailureResults(entry.Adds, description, statusCode) ?? [],
                        UpdateResults = BuildFeatureFailureResults(entry.Updates, description, statusCode) ?? [],
                        DeleteResults = BuildDeleteFailureResults(entry.Deletes, description, statusCode) ?? []
                    };
                }
            }

            mayHaveCommitted = anyLayerCommitted || anyLayerMayHaveCommitted;
            if (anyLayerCommitted &&
                idempotencyStore is not null &&
                heldReservation is { } nonTxScope &&
                heldReservationToken is { } nonTxToken)
            {
                await idempotencyStore.SetServiceEditsAsync(nonTxScope, nonTxToken, results, CancellationToken.None).ConfigureAwait(false);
            }

            return CreateServiceApplyEditsResult(results, StatusCodes.Status200OK);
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

    internal static string? ValidateServiceLayerEditsLimits(
        ServiceLayerEdits[] layerEdits,
        EditLimits editLimits,
        int maxLayers)
    {
        if (layerEdits.Length > editLimits.MaxEditsPerTransaction)
        {
            return $"Service applyEdits request exceeds the maximum of {editLimits.MaxEditsPerTransaction} layer edit entries.";
        }

        var distinctLayerIds = new HashSet<int>();
        long cumulativeEdits = 0;
        foreach (var entry in layerEdits)
        {
            if (entry is null)
            {
                return "Service applyEdits entries must be JSON objects.";
            }

            if (distinctLayerIds.Add(entry.Id) && distinctLayerIds.Count > maxLayers)
            {
                return $"Service applyEdits request cannot target more than {maxLayers} distinct layers.";
            }

            cumulativeEdits += (entry.Adds?.Length ?? 0) + (entry.Updates?.Length ?? 0) + (entry.Deletes?.Length ?? 0);
            if (cumulativeEdits > editLimits.MaxEditsPerTransaction)
            {
                return $"Total edits ({cumulativeEdits}) exceed the maximum allowed per transaction ({editLimits.MaxEditsPerTransaction}).";
            }
        }

        return null;
    }

    internal static ServiceLayerEdits[] CoalesceServiceLayerEdits(ServiceLayerEdits[] layerEdits)
    {
        var orderedLayerIds = new List<int>();
        var accumulators = new Dictionary<int, ServiceLayerEditAccumulator>();
        foreach (var entry in layerEdits)
        {
            if (!accumulators.TryGetValue(entry.Id, out var accumulator))
            {
                orderedLayerIds.Add(entry.Id);
                accumulator = new ServiceLayerEditAccumulator(entry.Id);
                accumulators[entry.Id] = accumulator;
            }

            accumulator.Add(entry);
        }

        var orderedLayers = new ServiceLayerEdits[orderedLayerIds.Count];
        for (var i = 0; i < orderedLayerIds.Count; i++)
        {
            orderedLayers[i] = accumulators[orderedLayerIds[i]].ToServiceLayerEdits();
        }

        return orderedLayers;
    }

    private static bool HasCommittedEditResult(ApplyEditsResponse response)
        => (response.AddResults?.Any(static r => r.Success) == true)
            || (response.UpdateResults?.Any(static r => r.Success) == true)
            || (response.DeleteResults?.Any(static r => r.Success) == true);

    private static bool HasCommitOutcomeUnknown(ApplyEditsResponse response)
        => (response.AddResults?.Any(static r => r.Error?.Code == GeoServicesEditErrorCodes.CommitOutcomeUnknown) == true)
            || (response.UpdateResults?.Any(static r => r.Error?.Code == GeoServicesEditErrorCodes.CommitOutcomeUnknown) == true)
            || (response.DeleteResults?.Any(static r => r.Error?.Code == GeoServicesEditErrorCodes.CommitOutcomeUnknown) == true);

    private sealed class ServiceLayerEditAccumulator(int layerId)
    {
        private List<GeoServicesFeature>? _adds;
        private List<GeoServicesFeature>? _updates;
        private List<object>? _deletes;

        public void Add(ServiceLayerEdits entry)
        {
            if (entry.Adds is { Length: > 0 } adds)
            {
                _adds ??= [];
                _adds.AddRange(adds);
            }

            if (entry.Updates is { Length: > 0 } updates)
            {
                _updates ??= [];
                _updates.AddRange(updates);
            }

            if (entry.Deletes is { Length: > 0 } deletes)
            {
                _deletes ??= [];
                _deletes.AddRange(deletes);
            }
        }

        public ServiceLayerEdits ToServiceLayerEdits()
            => new()
            {
                Id = layerId,
                Adds = _adds is { Count: > 0 } ? [.. _adds] : null,
                Updates = _updates is { Count: > 0 } ? [.. _updates] : null,
                Deletes = _deletes is { Count: > 0 } ? [.. _deletes] : null
            };
    }

    internal static IResult CreateServiceApplyEditsResult(
        ServiceLayerEditResult[] results,
        int statusCode = StatusCodes.Status200OK)
        => Results.Json(results, FeatureServerJsonContext.Default.ServiceLayerEditResultArray,
            statusCode: statusCode, contentType: "application/json");

    internal static EditResult[]? BuildAddFailureResults(GeoServicesFeature[]? adds, string description, int? statusCode = null)
    {
        if (adds is not { Length: > 0 })
        {
            return null;
        }

        var errorCode = ResolveLayerFailureErrorCode(statusCode, objectId: null, isAdd: true, isDelete: false);
        var failures = new EditResult[adds.Length];
        for (var i = 0; i < adds.Length; i++)
        {
            failures[i] = CreateLayerFailureResult(objectId: null, description, errorCode);
        }

        return failures;
    }

    internal static EditResult[]? BuildFeatureFailureResults(GeoServicesFeature[]? features, string description, int? statusCode = null)
    {
        if (features is not { Length: > 0 })
        {
            return null;
        }

        var failures = new EditResult[features.Length];
        for (var i = 0; i < features.Length; i++)
        {
            var objectId = TryGetSubmittedObjectId(features[i]);
            var errorCode = ResolveLayerFailureErrorCode(statusCode, objectId, isAdd: false, isDelete: false);
            failures[i] = CreateLayerFailureResult(objectId, description, errorCode);
        }

        return failures;
    }

    internal static EditResult[]? BuildDeleteFailureResults(object[]? deletes, string description, int? statusCode = null)
    {
        if (deletes is not { Length: > 0 })
        {
            return null;
        }

        var failures = new EditResult[deletes.Length];
        for (var i = 0; i < deletes.Length; i++)
        {
            var objectId = FeatureServerValueParser.TryConvertToLong(deletes[i], out var parsed)
                ? parsed
                : (long?)null;
            var errorCode = ResolveLayerFailureErrorCode(statusCode, objectId, isAdd: false, isDelete: true);
            failures[i] = CreateLayerFailureResult(objectId, description, errorCode);
        }

        return failures;
    }

    internal static EditResult CreateLayerFailureResult(
        long? objectId,
        string description,
        int errorCode = GeoServicesEditErrorCodes.GenericFailure)
        => new()
        {
            ObjectId = objectId,
            Success = false,
            Error = new EditError { Code = errorCode, Description = description }
        };

    private static int? ResolveLayerResultStatusCode(IResult layerResult)
    {
        if (layerResult is IValueHttpResult { Value: ApiErrorResponse { Error.Code: > 0 } apiError })
        {
            return apiError.Error.Code;
        }

        return (layerResult as IStatusCodeHttpResult)?.StatusCode;
    }

    private static string? ResolveLayerResultErrorDescription(IResult layerResult)
    {
        if (layerResult is IValueHttpResult { Value: ApiErrorResponse { Error.Message: { Length: > 0 } message } })
        {
            return message;
        }

        return null;
    }

    internal static int ResolveLayerFailureErrorCode(int? statusCode, long? objectId, bool isAdd, bool isDelete)
    {
        if (statusCode is (>= 1000 and <= 1019)
            or GeoServicesEditErrorCodes.InvalidObjectId
            or GeoServicesEditErrorCodes.UpdateConflict
            or GeoServicesEditErrorCodes.FeatureLocked
            or GeoServicesEditErrorCodes.ValidationFailed
            or GeoServicesEditErrorCodes.CommitOutcomeUnknown)
        {
            return statusCode.Value;
        }

        if (!isAdd && objectId is null or <= 0)
        {
            return GeoServicesEditErrorCodes.InvalidObjectId;
        }

        return statusCode switch
        {
            StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or 498 or 499 => GeoServicesEditErrorCodes.NotPermitted,
            StatusCodes.Status404NotFound => isDelete ? GeoServicesEditErrorCodes.DeleteNotFound : GeoServicesEditErrorCodes.NotFound,
            StatusCodes.Status409Conflict or StatusCodes.Status412PreconditionFailed => GeoServicesEditErrorCodes.UpdateConflict,
            StatusCodes.Status423Locked => GeoServicesEditErrorCodes.FeatureLocked,
            StatusCodes.Status400BadRequest or StatusCodes.Status422UnprocessableEntity => GeoServicesEditErrorCodes.ValidationFailed,
            _ => GeoServicesEditErrorCodes.GenericFailure
        };
    }

    // Best-effort objectId extraction from a submitted feature's attributes. The service-level
    // applyEdits handler does not resolve the per-layer resource, so the canonical OBJECTID
    // field name is used (matching the GSR default objectIdField).
    private static long? TryGetSubmittedObjectId(GeoServicesFeature feature)
    {
        if (feature.Attributes is not { Count: > 0 } attributes)
        {
            return null;
        }

        using var entries = attributes.GetEnumerator();
        while (entries.MoveNext())
        {
            var entry = entries.Current;
            if (string.Equals(entry.Key, FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) &&
                FeatureServerValueParser.TryConvertToLong(entry.Value, out var objectId))
            {
                return objectId;
            }
        }

        return null;
    }

    private static async Task<(ServiceLayerEdits[]? Request, IReadOnlyDictionary<string, StringValues>? BodyValues, string? Error, IResult? ErrorResult)> TryReadServiceApplyEditsRequestAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken);
            var editsJson = form["edits"].ToString();
            var values = form.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(editsJson))
            {
                return (null, values, null, null);
            }

            return (JsonSerializer.Deserialize(editsJson, FeatureServerJsonContext.Default.ServiceLayerEditsArray), values, null, null);
        }

        if (request.ContentLength is 0)
        {
            return (null, null, null, null);
        }

        if (!TryValidateRequestContentType(request, out var receivedContentType))
        {
            return (null, null, null, CreateUnsupportedRequestContentTypeResult(request.HttpContext, receivedContentType));
        }

        return (await JsonSerializer.DeserializeAsync(
            request.Body,
            FeatureServerJsonContext.Default.ServiceLayerEditsArray,
            cancellationToken), null, null, null);
    }

    private static void ApplyStandaloneEditDefaults(ApplyEditsRequest request)
    {
        if (!request.RollbackOnFailureExplicitlySet)
        {
            request.RollbackOnFailure = true;
        }
    }

    private static async Task<IResult?> RequireLayerWriteAccessBeforeBodyAsync(
        string serviceId,
        int layerId,
        HttpContext context,
        CancellationToken cancellationToken,
        AuthorizationOperation? operation = null)
    {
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
        // A specific operation narrows the check for the single-verb add/update/delete endpoints.
        // A null operation (applyEdits) is a MIXED payload: keep the pre-body gate coarse
        // (representative write op for the resource-access seam, any-write for the data-editor
        // gate) because the real per-edit-type enforcement runs in FeatureServerEditsHandler on
        // the parsed body (BH3-001/BH3-014). Narrowing here would wrongly reject an insert-only
        // grantee that submits an adds-only applyEdits payload.
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, operation ?? AuthorizationOperation.Update, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // Per-operation authorization (BH3-001/BH3-014): thread the specific operation into the
        // data-editor gate for the single-verb endpoints so the pre-body check cannot be satisfied
        // by a grant for a different operation. applyEdits (null) stays coarse here.
        return operation is { } op
            ? await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                resource,
                service,
                op,
                cancellationToken)
            : await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                resource,
                service,
                cancellationToken);
    }

    private static async Task<IResult?> RequireServiceWriteAccessBeforeBodyAsync(
        string serviceId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var accessError = await AccessPolicyHelpers.RequireServiceAccessAsync(
            context, service, AuthorizationOperation.Update, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        // Coarse pre-body gate for the MIXED service-level applyEdits (multi-layer, mixed
        // insert/update/delete). A single per-operation distinction does not apply at the service
        // scope; the real per-edit-type enforcement runs per layer in FeatureServerEditsHandler on
        // the parsed body (BH3-001/BH3-014).
        return await ServiceDataEditorAuthorization.RequireServiceDataEditorAsync(
            context,
            service,
            cancellationToken);
    }

    private static async Task<IResult> ExecuteEditsRequestAsync(
        string serviceId,
        int layerId,
        HttpContext context,
        Honua.Core.Configuration.EditLimits editLimits,
        ApplyEditsRequest request,
        string operationName)
    {
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.ApplyEdits, out var parameterError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parameterError ?? "Invalid query parameter."]);
        }

        if (!TryApplyEditOptionsFromQuery(request, context.Request.Query, out var queryError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"Invalid {operationName} request",
                [queryError ?? "Invalid query parameters."]);
        }

        if (!TryValidateOutputFormat(request.F, JsonOnlyFormats, out var normalizedFormat, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"Invalid {operationName} request",
                [formatError ?? "Output format is not supported."]);
        }

        request.F = normalizedFormat;

        if (GeoServicesEditInputSpatialReference.Apply(request) is { } inSrError)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"Invalid {operationName} request",
                [inSrError]);
        }

        var unsupportedControlError = CreateUnsupportedEditControlError(context, request);
        if (unsupportedControlError is not null)
        {
            return unsupportedControlError;
        }

        // gdbVersion is resolved to a branch VersionContext inside the edits handler
        // (ADR-0051): absent/DEFAULT keeps the byte-identical non-versioned path.

        var editsHandler = ResolveEditsHandler(context);
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var result = await editsHandler.HandleApplyEditsAsync(
            serviceId,
            layerId,
            request,
            editLimits,
            cancellationToken: cancellationToken);
        return StampEditMoment(context, request, result);
    }

    // An applyEdits control this server cannot honor is a 400, not an accepted no-op, because ignoring it would drop edits or change the promised result.
    private static IResult? CreateUnsupportedEditControlError(HttpContext context, ApplyEditsRequest request)
    {
        if (request.Attachments is { Length: > 0 })
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "attachments edits are not supported");
        }

        if (request.AssetMaps is { Length: > 0 })
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "assetMaps edits are not supported");
        }

        if (request.Async)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "async applyEdits is not supported",
                ["Omit async or set it to false; edits are applied synchronously."]);
        }

        if (request.UseUniqueIds)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "useUniqueIds is not supported",
                ["Set useUniqueIds to false and supply objectIds in attributes."]);
        }

        if (!string.IsNullOrEmpty(request.EditsUploadId) || !string.IsNullOrEmpty(request.EditsUploadFormat))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "editsUploadId and editsUploadFormat are not supported",
                ["Send the edits inline in adds, updates and deletes."]);
        }

        if (request.DatumTransformation is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "datumTransformation is not supported",
                ["Edit geometries must already be in the layer spatial reference."]);
        }

        return null;
    }

    // editMoment is emitted only when returnEditMoment=true, a replay reports the original moment, and the replay record itself is never mutated.
    private static IResult StampEditMoment(HttpContext context, ApplyEditsRequest request, IResult result)
    {
        if (result is not Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse> { Value: { } response } json)
        {
            return result;
        }

        long? editMoment = request.ReturnEditMoment ? response.EditMoment ?? ResolveEditMoment(context) : null;
        if (response.EditMoment == editMoment)
        {
            return result;
        }

        var stamped = new ApplyEditsResponse
        {
            AddResults = response.AddResults,
            UpdateResults = response.UpdateResults,
            DeleteResults = response.DeleteResults,
            Success = response.Success,
            EditMoment = editMoment,
        };
        return Results.Json(
            stamped,
            FeatureServerJsonContext.Default.ApplyEditsResponse,
            contentType: json.ContentType,
            statusCode: json.StatusCode);
    }

    private static long ResolveEditMoment(HttpContext context)
        => (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

    private static bool TryApplyEditOptionsFromQuery(
        ApplyEditsRequest request,
        IQueryCollection query,
        out string? error)
    {
        var values = ToCaseInsensitiveDictionary(query);
        return TryApplyEditOptionsFromValues(request, values, out error);
    }

    private static bool TryApplyEditOptionsFromValues(
        ApplyEditsRequest request,
        IReadOnlyDictionary<string, StringValues> values,
        out string? error)
    {
        error = null;

        if (TryGetValue(values, "rollbackOnFailure", out var rollbackQueryRaw) && !StringValues.IsNullOrEmpty(rollbackQueryRaw))
        {
            request.RollbackOnFailureExplicitlySet = true;
        }

        if (!TryParseBoolValue(values, "rollbackOnFailure", request.RollbackOnFailure, out var rollbackOnFailure, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "useGlobalIds", request.UseGlobalIds, out var useGlobalIds, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnEditMoment", request.ReturnEditMoment, out var returnEditMoment, out error))
        {
            return false;
        }

        request.RollbackOnFailure = rollbackOnFailure;
        request.UseGlobalIds = useGlobalIds;
        request.ReturnEditMoment = returnEditMoment;

        var f = GetValueString(values, "f");
        if (!string.IsNullOrWhiteSpace(f))
        {
            request.F = f;
        }

        var gdbVersion = GetValueString(values, "gdbVersion");
        if (!string.IsNullOrWhiteSpace(gdbVersion))
        {
            request.GdbVersion = gdbVersion;
        }

        var inSr = GetValueString(values, "inSR");
        if (!string.IsNullOrWhiteSpace(inSr))
        {
            request.InSr = inSr;
        }

        if (TryGetValue(values, "attachments", out var attachmentsRaw) && !IsEmptyEditPayload(attachmentsRaw.ToString()))
        {
            request.Attachments = [attachmentsRaw.ToString()];
        }

        return TryParseUnsupportedEditControls(values, request, out error);
    }

    // An empty string, an empty JSON array, and false are the accepted defaults for unsupported applyEdits controls; any other value is rejected.
    private static bool TryParseUnsupportedEditControls(
        IReadOnlyDictionary<string, StringValues> values,
        ApplyEditsRequest request,
        out string? error)
    {
        if (!TryParseBoolValue(values, "async", request.Async, out var isAsync, out error) ||
            !TryParseBoolValue(values, "useUniqueIds", request.UseUniqueIds, out var useUniqueIds, out error))
        {
            return false;
        }

        request.Async = isAsync;
        request.UseUniqueIds = useUniqueIds;
        request.EditsUploadId = GetValueString(values, "editsUploadId") is { Length: > 0 } uploadId ? uploadId : request.EditsUploadId;
        request.EditsUploadFormat = GetValueString(values, "editsUploadFormat") is { Length: > 0 } uploadFormat ? uploadFormat : request.EditsUploadFormat;
        if (GetValueString(values, "assetMaps") is { } assetMaps && !IsEmptyEditPayload(assetMaps))
        {
            request.AssetMaps = [assetMaps];
        }

        if (GetValueString(values, "datumTransformation") is { } datumTransformation && !IsEmptyEditPayload(datumTransformation))
        {
            request.DatumTransformation = datumTransformation;
        }

        return true;
    }

    private static bool IsEmptyEditPayload(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind switch
            {
                JsonValueKind.Null => true,
                JsonValueKind.String => string.IsNullOrWhiteSpace(document.RootElement.GetString()),
                JsonValueKind.Array => document.RootElement.GetArrayLength() == 0,
                _ => false,
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasServiceAttachmentPayload(JsonElement? payload)
        => payload is { } value && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;

    private static bool TryApplyDeleteIdsFromQuery(
        ApplyEditsRequest request,
        IQueryCollection query,
        out string? error)
    {
        error = null;
        if (request.Deletes is { Length: > 0 } || query.Count == 0)
        {
            return true;
        }

        var values = ToCaseInsensitiveDictionary(query);
        if (!TryParseDeletes(values, "objectIds", out var deletes, out error))
        {
            return false;
        }

        if (deletes == null && !TryParseDeletes(values, "deletes", out deletes, out error))
        {
            return false;
        }

        if (deletes != null)
        {
            request.Deletes = deletes;
        }

        return true;
    }

    private static async Task<(ApplyEditsRequest? Request, string? Error, IResult? ErrorResult)> TryReadApplyEditsRequestAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken);
            var values = form.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var parsed = TryParseApplyEditsRequest(values);
            return (parsed.Request, parsed.Error, null);
        }

        if (request.ContentLength is 0)
        {
            return (new ApplyEditsRequest(), null, null);
        }

        if (!TryValidateRequestContentType(request, out var receivedContentType))
        {
            return (null, null, ValidationErrorHelpers.CreateUnsupportedMediaType(
                request.HttpContext,
                receivedContentType ?? "(missing)",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "application/json",
                    "application/*+json",
                    "application/x-www-form-urlencoded",
                    "multipart/form-data"
                }));
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            var parsed = document.Deserialize(FeatureServerJsonContext.Default.ApplyEditsRequest);
            if (parsed == null)
            {
                return (null, "Invalid JSON payload.", null);
            }

            if (parsed.DatumTransformation is JsonElement datumElement && IsEmptyEditPayload(datumElement.GetRawText()))
            {
                parsed.DatumTransformation = null;
            }

            ReadJsonInputSpatialReference(document.RootElement, parsed);
            return (parsed, null, null);
        }
        catch (JsonException)
        {
            return (null, "Invalid JSON payload.", null);
        }
    }

    private static async Task<(ApplyEditsRequest? Request, string? Error, IResult? ErrorResult)> TryReadFeatureArrayRequestAsync(
        HttpRequest request,
        string primaryKey,
        string fallbackKey,
        bool assignToAdds,
        CancellationToken cancellationToken)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken);
            var values = form.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var parsed = TryParseFeatureArrayRequestFromValues(values, primaryKey, fallbackKey, assignToAdds);
            return (parsed.Request, parsed.Error, null);
        }

        if (request.ContentLength is 0)
        {
            return (new ApplyEditsRequest(), null, null);
        }

        if (!TryValidateRequestContentType(request, out var receivedContentType))
        {
            return (null, null, ValidationErrorHelpers.CreateUnsupportedMediaType(
                request.HttpContext,
                receivedContentType ?? "(missing)",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "application/json",
                    "application/*+json",
                    "application/x-www-form-urlencoded",
                    "multipart/form-data"
                }));
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, "Invalid JSON payload.", null);
            }

            var parsed = TryParseFeatureArrayRequestFromJson(document.RootElement, primaryKey, fallbackKey, assignToAdds);
            return (parsed.Request, parsed.Error, null);
        }
        catch (JsonException)
        {
            return (null, "Invalid JSON payload.", null);
        }
    }

    private static readonly string[] DeleteFilterParameterKeys =
    [
        "where",
        "geometry",
        "geometryType",
        "spatialRel",
        "inSR"
    ];

    private static async Task<(ApplyEditsRequest? Request, IReadOnlyDictionary<string, StringValues>? BodyValues, string? Error, IResult? ErrorResult)> TryReadDeleteFeaturesRequestAsync(
        HttpRequest request,
        ICommonQueryValidator queryValidator,
        CancellationToken cancellationToken)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken);
            var values = form.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            if (!TryValidateAllowedParameters(values, queryValidator, DeleteFeaturesAllowedBodyParameters, out var bodyParameterError))
            {
                return (null, null, bodyParameterError ?? "Invalid request parameter.", null);
            }

            var parsed = TryParseDeleteFeaturesRequestFromValues(values);
            return (parsed.Request, ExtractDeleteFilterParameters(values), parsed.Error, null);
        }

        // A deleteFeatures request may carry no body at all when every selection
        // parameter (objectIds/where/geometry) is supplied in the query string. GSR
        // clients commonly POST these as a bodyless request, which arrives with no
        // Content-Length (null) and no Content-Type. Treat an absent/empty body as an
        // empty request so the query-string filter can drive row selection, rather than
        // rejecting it as an unsupported media type.
        if (request.ContentLength is null or 0 && string.IsNullOrEmpty(request.ContentType))
        {
            return (new ApplyEditsRequest(), null, null, null);
        }

        if (!TryValidateRequestContentType(request, out var receivedContentType))
        {
            return (null, null, null, ValidationErrorHelpers.CreateUnsupportedMediaType(
                request.HttpContext,
                receivedContentType ?? "(missing)",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "application/json",
                    "application/*+json",
                    "application/x-www-form-urlencoded",
                    "multipart/form-data"
                }));
        }

        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null, "Invalid JSON payload.", null);
            }

            var jsonParameterError = ValidateDeleteFeaturesJsonParameters(document.RootElement, queryValidator);
            if (jsonParameterError is not null)
            {
                return (null, null, jsonParameterError, null);
            }

            var parsed = TryParseDeleteFeaturesRequestFromJson(document.RootElement);
            return (parsed.Request, ExtractDeleteFilterParametersFromJson(document.RootElement), parsed.Error, null);
        }
        catch (JsonException)
        {
            return (null, null, "Invalid JSON payload.", null);
        }
    }

    private static string? ValidateDeleteFeaturesJsonParameters(JsonElement root, ICommonQueryValidator queryValidator)
    {
        var keys = new List<string>();
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals("callback", StringComparison.OrdinalIgnoreCase))
            {
                keys.Add(property.Name);
            }
        }

        return QueryParameterValidationHelpers.GetValidationError(
            queryValidator,
            keys.ToArray(),
            DeleteFeaturesAllowedBodyParameters);
    }

    private static Dictionary<string, StringValues>? ExtractDeleteFilterParameters(
        IReadOnlyDictionary<string, StringValues> values)
    {
        Dictionary<string, StringValues>? filter = null;
        var keyIndex = 0;
        while (keyIndex < DeleteFilterParameterKeys.Length)
        {
            var key = DeleteFilterParameterKeys[keyIndex];
            if (TryGetValue(values, key, out var raw) &&
                !StringValues.IsNullOrEmpty(raw))
            {
                filter ??= new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
                filter[key] = raw;
            }

            keyIndex++;
        }

        return filter;
    }

    private static Dictionary<string, StringValues>? ExtractDeleteFilterParametersFromJson(JsonElement root)
    {
        Dictionary<string, StringValues>? filter = null;
        foreach (var key in DeleteFilterParameterKeys)
        {
            if (!root.TryGetProperty(key, out var element))
            {
                continue;
            }

            var value = element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => element.GetRawText()
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                filter ??= new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
                filter[key] = value;
            }
        }

        return filter;
    }

    private static (ApplyEditsRequest? Request, string? Error) TryParseApplyEditsRequest(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var request = new ApplyEditsRequest();

        if (!TryParseGeoServicesFeatures(values, "adds", out var adds, out var error))
        {
            return (null, error);
        }

        if (!TryParseGeoServicesFeatures(values, "updates", out var updates, out error))
        {
            return (null, error);
        }

        if (!TryParseDeletes(values, "deletes", out var deletes, out error))
        {
            return (null, error);
        }

        if (!TryParseRequestOptions(values, request, out error))
        {
            return (null, error);
        }

        request.Adds = adds;
        request.Updates = updates;
        request.Deletes = deletes;

        return (request, null);
    }

    private static (ApplyEditsRequest? Request, string? Error) TryParseFeatureArrayRequestFromValues(
        IReadOnlyDictionary<string, StringValues> values,
        string primaryKey,
        string fallbackKey,
        bool assignToAdds)
    {
        var request = new ApplyEditsRequest();
        if (!TryParseRequestOptions(values, request, out var error))
        {
            return (null, error);
        }

        if (!TryParseGeoServicesFeatures(values, primaryKey, out var features, out error))
        {
            return (null, error);
        }

        if (features == null && !string.Equals(primaryKey, fallbackKey, StringComparison.OrdinalIgnoreCase) &&
            !TryParseGeoServicesFeatures(values, fallbackKey, out features, out error))
        {
            return (null, error);
        }

        if (assignToAdds)
        {
            request.Adds = features;
        }
        else
        {
            request.Updates = features;
        }

        return (request, null);
    }

    private static (ApplyEditsRequest? Request, string? Error) TryParseFeatureArrayRequestFromJson(
        JsonElement root,
        string primaryKey,
        string fallbackKey,
        bool assignToAdds)
    {
        var request = new ApplyEditsRequest();
        if (!TryParseRequestOptions(root, request, out var error))
        {
            return (null, error);
        }

        if (!TryParseGeoServicesFeatures(root, primaryKey, out var features, out error))
        {
            return (null, error);
        }

        if (features == null && !string.Equals(primaryKey, fallbackKey, StringComparison.OrdinalIgnoreCase) &&
            !TryParseGeoServicesFeatures(root, fallbackKey, out features, out error))
        {
            return (null, error);
        }

        if (assignToAdds)
        {
            request.Adds = features;
        }
        else
        {
            request.Updates = features;
        }

        return (request, null);
    }

    private static (ApplyEditsRequest? Request, string? Error) TryParseDeleteFeaturesRequestFromValues(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var request = new ApplyEditsRequest();
        if (!TryParseRequestOptions(values, request, out var error))
        {
            return (null, error);
        }

        if (!TryParseDeletes(values, "objectIds", out var deletes, out error))
        {
            return (null, error);
        }

        if (deletes == null && !TryParseDeletes(values, "deletes", out deletes, out error))
        {
            return (null, error);
        }

        request.Deletes = deletes;
        return (request, null);
    }

    private static (ApplyEditsRequest? Request, string? Error) TryParseDeleteFeaturesRequestFromJson(JsonElement root)
    {
        var request = new ApplyEditsRequest();
        if (!TryParseRequestOptions(root, request, out var error))
        {
            return (null, error);
        }

        if (!TryParseDeletes(root, "objectIds", out var deletes, out error))
        {
            return (null, error);
        }

        if (deletes == null && !TryParseDeletes(root, "deletes", out deletes, out error))
        {
            return (null, error);
        }

        request.Deletes = deletes;
        return (request, null);
    }

    private static bool TryParseRequestOptions(
        IReadOnlyDictionary<string, StringValues> values,
        ApplyEditsRequest request,
        out string? error)
    {
        error = null;

        if (TryGetValue(values, "rollbackOnFailure", out var rollbackRaw) && !StringValues.IsNullOrEmpty(rollbackRaw))
        {
            request.RollbackOnFailureExplicitlySet = true;
        }

        if (!TryParseBoolValue(values, "rollbackOnFailure", request.RollbackOnFailure, out var rollbackOnFailure, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "useGlobalIds", request.UseGlobalIds, out var useGlobalIds, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnEditMoment", request.ReturnEditMoment, out var returnEditMoment, out error))
        {
            return false;
        }

        request.RollbackOnFailure = rollbackOnFailure;
        request.UseGlobalIds = useGlobalIds;
        request.ReturnEditMoment = returnEditMoment;
        ReadFormTextOptions(values, request);
        return TryParseUnsupportedEditControls(values, request, out error);
    }

    private static void ReadFormTextOptions(IReadOnlyDictionary<string, StringValues> values, ApplyEditsRequest request)
    {
        request.F = GetValueString(values, "f");
        request.GdbVersion = GetValueString(values, "gdbVersion");
        request.InSr = GetValueString(values, "inSR");
        if (TryGetValue(values, "attachments", out var attachmentsRaw) && !IsEmptyEditPayload(attachmentsRaw.ToString()))
        {
            request.Attachments = [attachmentsRaw.ToString()];
        }
    }

    private static void ReadJsonTextOptions(JsonElement root, ApplyEditsRequest request)
    {
        if (root.TryGetProperty("f", out var formatElement) && formatElement.ValueKind == JsonValueKind.String)
        {
            request.F = formatElement.GetString();
        }

        if (root.TryGetProperty("gdbVersion", out var gdbVersionElement) && gdbVersionElement.ValueKind == JsonValueKind.String)
        {
            request.GdbVersion = gdbVersionElement.GetString();
        }

        if (root.TryGetProperty("attachments", out var attachmentsElement) && !IsEmptyEditPayload(attachmentsElement.GetRawText()))
        {
            request.Attachments = [attachmentsElement.GetRawText()];
        }

        ReadJsonInputSpatialReference(root, request);
    }

    private static void ReadJsonInputSpatialReference(JsonElement root, ApplyEditsRequest request)
    {
        if (root.TryGetProperty("inSR", out var inSrElement) && inSrElement.ValueKind != JsonValueKind.Null)
        {
            request.InSr = inSrElement.ValueKind == JsonValueKind.String ? inSrElement.GetString() : inSrElement.GetRawText();
        }
    }

    private static bool TryParseRequestOptions(
        JsonElement root,
        ApplyEditsRequest request,
        out string? error)
    {
        error = null;

        if (root.TryGetProperty("rollbackOnFailure", out var rollbackElement))
        {
            request.RollbackOnFailureExplicitlySet = true;
            if (!TryParseBooleanElement(rollbackElement, out var rollbackOnFailure))
            {
                error = "rollbackOnFailure must be a boolean value";
                return false;
            }

            request.RollbackOnFailure = rollbackOnFailure;
        }

        if (root.TryGetProperty("useGlobalIds", out var globalIdsElement))
        {
            if (!TryParseBooleanElement(globalIdsElement, out var useGlobalIds))
            {
                error = "useGlobalIds must be a boolean value";
                return false;
            }

            request.UseGlobalIds = useGlobalIds;
        }

        if (root.TryGetProperty("returnEditMoment", out var editMomentElement))
        {
            if (!TryParseBooleanElement(editMomentElement, out var returnEditMoment))
            {
                error = "returnEditMoment must be a boolean value";
                return false;
            }

            request.ReturnEditMoment = returnEditMoment;
        }

        ReadJsonTextOptions(root, request);

        // Unsupported GSR controls: read them so a non-default value is rejected, not dropped.
        if (root.TryGetProperty("async", out var asyncElement))
        {
            if (!TryParseBooleanElement(asyncElement, out var isAsync))
            {
                error = "async must be a boolean value";
                return false;
            }

            request.Async = isAsync;
        }

        if (root.TryGetProperty("useUniqueIds", out var uniqueIdsElement))
        {
            if (!TryParseBooleanElement(uniqueIdsElement, out var useUniqueIds))
            {
                error = "useUniqueIds must be a boolean value";
                return false;
            }

            request.UseUniqueIds = useUniqueIds;
        }

        if (root.TryGetProperty("editsUploadId", out var uploadIdElement) && uploadIdElement.ValueKind != JsonValueKind.Null)
        {
            request.EditsUploadId = uploadIdElement.ToString();
        }

        if (root.TryGetProperty("editsUploadFormat", out var uploadFormatElement) && uploadFormatElement.ValueKind != JsonValueKind.Null)
        {
            request.EditsUploadFormat = uploadFormatElement.ToString();
        }

        if (root.TryGetProperty("assetMaps", out var assetMapsElement) && !IsEmptyEditPayload(assetMapsElement.GetRawText()))
        {
            request.AssetMaps = [assetMapsElement.GetRawText()];
        }

        if (root.TryGetProperty("datumTransformation", out var datumElement) && !IsEmptyEditPayload(datumElement.GetRawText()))
        {
            request.DatumTransformation = datumElement.GetRawText();
        }

        return true;
    }

    private static bool TryParseGeoServicesFeatures(
        IReadOnlyDictionary<string, StringValues> values,
        string key,
        out GeoServicesFeature[]? features,
        out string? error)
    {
        features = null;
        error = null;

        if (!TryGetValue(values, key, out var raw) || StringValues.IsNullOrEmpty(raw))
        {
            return true;
        }

        var payload = raw.ToString();
        if (string.IsNullOrWhiteSpace(payload))
        {
            return true;
        }

        try
        {
            features = JsonSerializer.Deserialize(payload, FeatureServerJsonContext.Default.GeoServicesFeatureArray);
            return true;
        }
        catch (JsonException)
        {
            error = $"{key} must be valid JSON.";
            return false;
        }
    }

    private static bool TryParseGeoServicesFeatures(
        JsonElement root,
        string key,
        out GeoServicesFeature[]? features,
        out string? error)
    {
        features = null;
        error = null;

        if (!root.TryGetProperty(key, out var element))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var payload = element.GetString();
            if (string.IsNullOrWhiteSpace(payload))
            {
                return true;
            }

            try
            {
                features = JsonSerializer.Deserialize(payload, FeatureServerJsonContext.Default.GeoServicesFeatureArray);
                return true;
            }
            catch (JsonException)
            {
                error = $"{key} must be valid JSON.";
                return false;
            }
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            error = $"{key} must be a JSON array.";
            return false;
        }

        try
        {
            features = JsonSerializer.Deserialize(element.GetRawText(), FeatureServerJsonContext.Default.GeoServicesFeatureArray);
            return true;
        }
        catch (JsonException)
        {
            error = $"{key} must be valid JSON.";
            return false;
        }
    }

    private static bool TryParseDeletes(
        IReadOnlyDictionary<string, StringValues> values,
        string key,
        out object[]? deletes,
        out string? error)
    {
        deletes = null;
        error = null;

        if (!TryGetValue(values, key, out var raw) || StringValues.IsNullOrEmpty(raw))
        {
            return true;
        }

        var payload = raw.ToString();
        if (string.IsNullOrWhiteSpace(payload))
        {
            return true;
        }

        var trimmedPayload = payload.TrimStart();
        if (trimmedPayload.Length > 0 && trimmedPayload[0] == '[')
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    error = $"{key} must be a JSON array.";
                    return false;
                }

                var items = new List<object>();
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    items.Add(ConvertDeleteValue(element));
                }

                deletes = items.ToArray();
                return true;
            }
            catch (JsonException)
            {
                error = $"{key} must be valid JSON.";
                return false;
            }
        }

        if (HasEmptyDeleteToken(payload))
        {
            error = $"{key} contains an empty value.";
            return false;
        }

        deletes = ParseDeleteTokens(payload);
        return true;
    }

    private static bool TryParseDeletes(
        JsonElement root,
        string key,
        out object[]? deletes,
        out string? error)
    {
        deletes = null;
        error = null;

        if (!root.TryGetProperty(key, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var items = new List<object>();
            foreach (var item in element.EnumerateArray())
            {
                items.Add(ConvertDeleteValue(item));
            }

            deletes = items.ToArray();
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var payload = element.GetString() ?? string.Empty;
            if (HasEmptyDeleteToken(payload))
            {
                error = $"{key} contains an empty value.";
                return false;
            }

            deletes = ParseDeleteTokens(payload);
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            deletes = [ConvertDeleteValue(element)];
            return true;
        }

        error = $"{key} must be an array or comma-separated string.";
        return false;
    }

    private static object[] ParseDeleteTokens(string payload)
    {
        var tokens = payload.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return [];
        }

        var parsed = new object[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            parsed[i] = long.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                ? id
                : tokens[i];
        }

        return parsed;
    }

    private static bool HasEmptyDeleteToken(string value)
    {
        return value.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);
    }

    private static bool TryParseBooleanElement(JsonElement element, out bool value)
    {
        value = false;

        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var numeric))
        {
            value = numeric != 0;
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString();
            if (bool.TryParse(raw, out var parsedBool))
            {
                value = parsedBool;
                return true;
            }

            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
            {
                value = parsedInt != 0;
                return true;
            }
        }

        return false;
    }

    private static object ConvertDeleteValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt64(out var id) => id,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => element.GetRawText()
        };
    }
}
