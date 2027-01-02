// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Internal;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Protocols.OData;

internal sealed partial class ODataStreamingQueryHandler(
    ODataQueryDependencies dependencies,
    IStreamingFeatureStore streamingFeatureStore,
    ILogger<ODataStreamingQueryHandler> logger)
{
    private readonly IFeatureReader _featureReader = dependencies.FeatureReader;
    private readonly ODataFeatureProviderResolver? _featureProviderResolver = dependencies.FeatureProviderResolver;
    private readonly IGeometryService _geometryService = dependencies.GeometryService;
    private readonly ICrsRegistry _crsRegistry = dependencies.CrsRegistry;
    private readonly IStreamingFeatureStore _streamingFeatureStore = streamingFeatureStore ?? throw new ArgumentNullException(nameof(streamingFeatureStore));
    private readonly ODataValidationService _validationService = dependencies.ValidationService;
    private readonly ODataQuerySearchService _querySearchService = dependencies.QuerySearchService;
    private readonly ILogger<ODataStreamingQueryHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    private const string ODataProtocol = "OData";
    private const int StreamingThreshold = 1000;
    private const int FlushInterval = 32;
    private const string InvalidLayerIdFilterMessage = "LayerId filter must be a valid OData expression that resolves to a single layer.";

    public async Task<IResult> HandleGetFeaturesAsync(
        HttpContext context,
        int? layerId,
        [FromQuery(Name = "$filter")] string? filter = null,
        [FromQuery(Name = "$select")] string? select = null,
        [FromQuery(Name = "$orderby")] string? orderby = null,
        [FromQuery(Name = "$top")] string? top = null,
        [FromQuery(Name = "$skip")] string? skip = null,
        [FromQuery(Name = "$skiptoken")] string? skiptoken = null,
        [FromQuery(Name = "$count")] string? count = null,
        [FromQuery(Name = "$expand")] string? expand = null,
        [FromQuery(Name = "$compute")] string? compute = null,
        [FromQuery(Name = "$search")] string? search = null,
        [FromQuery(Name = "$apply")] string? apply = null,
        [FromQuery(Name = "$deltatoken")] string? deltatoken = null,
        [FromQuery(Name = "$format")] string? format = null,
        [FromQuery(Name = "bbox")] string? bbox = null,
        CancellationToken cancellationToken = default)
    {
        // Not converted to a `using` declaration: featureActivity is intentionally created
        // partway through the try block (only once layer validation resolves the effective
        // layer id), and both the catch blocks (RecordException) and the finally need to
        // observe whatever value it holds - including null if validation short-circuited
        // before the activity was started.
        Activity? featureActivity = null;
        try
        {
            var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
                context,
                _validationService,
                AllowedQueryParameters.Features);
            if (queryValidation != null)
            {
                return queryValidation;
            }

            if (ODataParsingUtilities.HasEmptyCommaSeparatedToken(select))
            {
                return ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    "$select contains an empty field expression.");
            }

            if (ODataParsingUtilities.HasEmptyCommaSeparatedToken(expand))
            {
                return ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    "$expand contains an empty navigation expression.");
            }

            var applyTrackChangesPreference = ODataUtilityService.HasTrackChangesPreference(
                context.Request.Headers["Prefer"].ToString());
            var trackChangesRequested = ODataUtilityService.RequestsTrackChanges(context.Request);

            DateTimeOffset? deltaSince = null;
            int? deltaLayerId = null;
            ODataDeltaService.DeltaQueryState? deltaState = null;
            DurableDeltaContinuation? durableDelta = null;
            if (context.Request.Query.ContainsKey("$deltatoken") && string.IsNullOrWhiteSpace(deltatoken))
            {
                return DeltaRecovery(context, "InvalidQueryOption", "A delta continuation cannot be empty.", 400);
            }
            if (deltatoken?.StartsWith("v2.", StringComparison.Ordinal) == true)
            {
                if (context.Request.Query.Keys.Any(key => key is not ("$deltatoken" or "$top")))
                {
                    return DeltaRecovery(context, "DeltaQueryMismatch", "Delta continuations cannot redefine their query.", 400);
                }
                var loaded = await ReadDurableDeltaAsync(context, deltatoken, cancellationToken);
                if (loaded.Error is not null) { return loaded.Error; }
                durableDelta = loaded.Continuation!;
                deltaState = durableDelta.Snapshot.Query;
                deltaLayerId = deltaState.LayerId;
                filter = deltaState.Filter;
                select = deltaState.Select;
                orderby = deltaState.OrderBy;
                expand = deltaState.Expand;
                compute = deltaState.Compute;
                format = deltaState.Format;
                count = deltaState.Count?.ToString()?.ToLowerInvariant();
                top ??= durableDelta.Snapshot.PageSize.ToString(CultureInfo.InvariantCulture);
                trackChangesRequested = true;
            }
            else if (!string.IsNullOrWhiteSpace(deltatoken))
            {
                var deltaValidation = ValidateDeltaRequestQuery(context.Request.Query.Keys);
                if (deltaValidation != null)
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "InvalidQueryOption",
                        deltaValidation);
                }

                if (!ODataDeltaService.TryDecode(deltatoken, out deltaState, out var deltaError))
                {
                    return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", deltaError!);
                }

                return DeltaRecovery(context, "DeltaTokenExpired", "Timestamp-only delta tokens require a new tracked baseline.", 410);
            }
            else if (trackChangesRequested &&
                     context.Request.Query.TryGetValue(ODataUtilityService.TrackChangesSnapshotParameter, out var snapshotValues))
            {
                if (!ODataDeltaService.TryDecode(snapshotValues.ToString(), out deltaState, out var snapshotError))
                {
                    return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", snapshotError!);
                }

                return DeltaRecovery(context, "DeltaTokenExpired", "Timestamp-only snapshot continuations require a new tracked baseline.", 410);
            }

            if (trackChangesRequested &&
                (!string.IsNullOrWhiteSpace(apply) || !string.IsNullOrWhiteSpace(search)))
            {
                return ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    "Change tracking is not supported with $search or $apply.");
            }

            var formatValidation = ODataRequestValidation.ValidateFormat(context, _validationService, format);
            if (formatValidation != null)
            {
                return formatValidation;
            }

            Honua.Core.Features.Shared.Models.BoundingBox? bboxFilter = null;
            if (!string.IsNullOrWhiteSpace(bbox))
            {
                var bboxValidation = _validationService.ValidateBbox(bbox, targetSrid: 4326);
                if (!bboxValidation.IsValid)
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "InvalidQueryOption",
                        bboxValidation.ErrorMessage ?? "Invalid bbox parameter.");
                }

                // Validation returns the lightweight Validation.BoundingBox; adapt it to the
                // canonical Shared.Models.BoundingBox that the shared query pipeline expects,
                // carrying the validated target SRID (4326).
                if (bboxValidation.Value is { } validatedBbox)
                {
                    bboxFilter = Honua.Core.Features.Shared.Models.BoundingBox.Create(
                        validatedBbox.MinX,
                        validatedBbox.MinY,
                        validatedBbox.MaxX,
                        validatedBbox.MaxY,
                        spatialReferenceId: 4326);
                }
            }

            if (!ODataRequestValidation.TryParsePaging(
                    context, _validationService, top, skip, skiptoken, count, filter, orderby,
                    out var paging, out var pagingError))
            {
                return pagingError!;
            }

            var (topValue, skipValue, countValue, pagination, useSkipToken) = paging!;
            var pageCursor = new ODataPageCursor { UseSkipToken = useSkipToken, AfterObjectId = paging!.AfterObjectId };
            if (pageCursor.AfterObjectId.HasValue && (!string.IsNullOrWhiteSpace(apply) || !string.IsNullOrWhiteSpace(search)))
            {
                return ODataUtilityService.CreateODataError(context, "InvalidQueryOption", "$skiptoken is not valid for this request.");
            }

            if (!ODataComputeService.TryParse(compute, out var computeExpressions, out var computeError))
            {
                return ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    computeError ?? "Invalid $compute expression.");
            }

            var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);

            if (!string.IsNullOrWhiteSpace(apply) && !string.IsNullOrWhiteSpace(search))
            {
                return ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    "$apply cannot be combined with $search.");
            }

            if (!string.IsNullOrWhiteSpace(apply))
            {
                if (!computeExpressions.IsDefaultOrEmpty)
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "InvalidQueryOption",
                        "$compute cannot be combined with $apply.");
                }

                if (ODataRequestValidation.RefuseApplyTopAbovePageSize(context, _validationService, topValue) is { } applyTopError)
                {
                    return applyTopError;
                }

                if (RequestedSort.ExceedsMaxTerms(orderby))
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "InvalidQueryOption",
                        RequestedSort.TooManyTermsMessage("$orderby"));
                }

                var resolvedLayerId = layerId;
                if (!resolvedLayerId.HasValue)
                {
                    if (!TryResolveLayerIdFromFilter(filter, out var layerResolution))
                    {
                        return ODataUtilityService.CreateODataError(
                            context,
                            "InvalidQueryOption",
                            layerResolution.ErrorMessage ?? "LayerId filter is required for $apply.",
                            400);
                    }

                    resolvedLayerId = layerResolution.LayerId;
                }

                var applyLayerValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
                    context,
                    resolvedLayerId.Value,
                    LayerValidationHelpers.ValidationProtocol.OData,
                    requiredProtocol: ODataProtocol,
                    cancellationToken: effectiveToken);
                if (!applyLayerValidation.IsValid)
                {
                    return applyLayerValidation.ErrorResult!;
                }

                var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);
                var result = await _querySearchService.HandleApplyAsync(
                    new(resolvedLayerId.Value, apply, layerId.HasValue ? null : filter, baseUrl, context)
                    {
                        Bbox = bboxFilter,
                        ResultOptions = new ODataApplyResultOptions(orderby, new ODataResultPage(skipValue, topValue), countValue == true ? ODataResultCount.Included : ODataResultCount.Omitted)
                        {
                            Filter = layerId.HasValue ? filter : null
                        }
                    },
                    effectiveToken);
                if (!ODataUtilityService.ShouldIncludeContext(context.Request, format))
                {
                    result = new ODataAggregationResult
                    {
                        Context = null,
                        Count = result.Count,
                        Value = result.Value
                    };
                }

                ODataUtilityService.SetODataHeaders(context);
                return Results.Json(result, ODataJsonContext.Default.ODataAggregationResult,
                    contentType: ODataUtilityService.GetODataContentType(context.Request, format));
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                if (!computeExpressions.IsDefaultOrEmpty)
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "InvalidQueryOption",
                        "$compute cannot be combined with $search.");
                }

                var resolvedLayerId = layerId;
                if (!resolvedLayerId.HasValue)
                {
                    if (!TryResolveLayerIdFromFilter(filter, out var layerResolution))
                    {
                        return ODataUtilityService.CreateODataError(
                            context,
                            "InvalidQueryOption",
                            layerResolution.ErrorMessage ?? "LayerId filter is required for $search.",
                            400);
                    }

                    resolvedLayerId = layerResolution.LayerId;
                }

                var searchLayerValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
                    context,
                    resolvedLayerId.Value,
                    LayerValidationHelpers.ValidationProtocol.OData,
                    requiredProtocol: ODataProtocol,
                    cancellationToken: effectiveToken);
                if (!searchLayerValidation.IsValid)
                {
                    return searchLayerValidation.ErrorResult!;
                }

                var baseUrl = ODataUtilityService.GetBaseUrl(context.Request);
                var result = await _querySearchService.HandleSearchAsync(
                    new ODataSearchRequest(resolvedLayerId.Value, search, baseUrl)
                    {
                        Top = topValue,
                        Skip = skipValue,
                        Count = countValue,
                        Filter = filter,
                        OrderBy = orderby,
                        Select = select,
                        Expand = expand,
                        Format = format,
                        Bbox = bboxFilter,
                        Context = context
                    },
                    effectiveToken);
                if (!ODataUtilityService.ShouldIncludeContext(context.Request, format))
                {
                    result = new ODataSearchResult
                    {
                        Context = null,
                        Count = result.Count,
                        Value = result.Value,
                        NextLink = result.NextLink
                    };
                }

                ODataCrsUtilities.SetFeatureResponseHeaders(context, searchLayerValidation.Resource!.ReadSrid() ?? 4326);
                return Results.Json(result, ODataJsonContext.Default.ODataSearchResult,
                    contentType: ODataUtilityService.GetODataContentType(context.Request, format));
            }

            if (!layerId.HasValue)
            {
                if (!TryResolveLayerIdFromFilter(filter, out var layerResolution))
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "InvalidQueryOption",
                        layerResolution.ErrorMessage ?? "LayerId filter is required for Features collection.",
                        400);
                }

                layerId = layerResolution.LayerId;
            }

            var (streamingLayer, layerError) = await ValidateStreamingLayerAsync(context, layerId.Value, effectiveToken);
            if (layerError is not null)
            {
                return layerError;
            }

            var (layerValidation, storageLayerId, publicLayerId) = streamingLayer;

            // A delta token records the public layer number, so compare after the route id is resolved.
            if (deltaLayerId.HasValue && deltaLayerId.Value != publicLayerId)
            {
                return ODataUtilityService.CreateODataError(
                    context,
                    "InvalidQueryOption",
                    "$deltatoken does not match the requested layer.");
            }

            var resource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, layerValidation.Resource!, effectiveToken).ConfigureAwait(false);
            var featureReader = await (_featureProviderResolver
                ?? throw new InvalidOperationException("Feature provider routing is not configured."))
                .ResolveQueryReaderAsync(
                    layerValidation.Snapshot!,
                    layerValidation.Service,
                    resource,
                    layerValidation.Publication,
                    storageLayerId,
                    requireCount: trackChangesRequested || countValue == true,
                    effectiveToken).ConfigureAwait(false);
            var deltaDefinition = deltaState ?? new ODataDeltaService.DeltaQueryState
            {
                Timestamp = DateTimeOffset.UtcNow,
                LayerId = publicLayerId,
                Filter = filter,
                Select = select,
                OrderBy = orderby,
                Expand = expand,
                Compute = compute,
                Format = format,
                Count = countValue
            };
            var effectiveFilter = deltaSince.HasValue
                ? ODataDeltaService.BuildDeltaFilter(filter, deltaSince.Value, deltaDefinition.UpperBoundTimestamp)
                : filter;

            var requestActivity = Activity.Current;
            requestActivity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
            requestActivity?.SetTag(HonuaTelemetry.Tags.LayerId, publicLayerId.ToString(CultureInfo.InvariantCulture));

            using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
            if (trackChangesRequested)
            {
                featureActivity = HonuaTelemetry.StartFeatureActivity("query", HonuaTelemetry.Protocols.OData,
                    publicLayerId.ToString(CultureInfo.InvariantCulture), context.TraceIdentifier);
                return await HandleDurableDeltaAsync(context, featureReader, resource, storageLayerId,
                    layerValidation.Snapshot!.Etag, deltaDefinition, durableDelta, pagination.Limit, pagination.Offset, bbox, effectiveToken);
            }

            // OData v4 allows $top=0 (a deliberately empty page, commonly paired with
            // $count=true for the total). The empty-page short-circuit lives in the
            // non-streaming handler, so delegate before building the canonical query: the
            // shared query validator rejects Limit <= 0 ("Limit must be greater than zero"),
            // which would otherwise turn a spec-valid $top=0 into a 400.
            if (pagination.Limit == 0)
            {
                var emptyPageHandler = context.RequestServices.GetRequiredService<ODataQueryHandler>();
                if (applyTrackChangesPreference)
                {
                    ODataUtilityService.ApplyTrackChangesPreference(context);
                }

                return await emptyPageHandler.HandleGetFeaturesNonStreamingAsync(
                    context,
                    layerId.Value,
                    filter,
                    select,
                    orderby,
                    topValue,
                    skipValue,
                    countValue,
                    expand,
                    pageCursor,
                    compute,
                    format,
                    deltaSince,
                    trackChangesRequested,
                    deltatoken,
                    deltaDefinition,
                    bboxFilter,
                    cancellationToken);
            }

            // Build feature query using query service
            var (featureQuery, queryError) = await _querySearchService.BuildFeatureQueryAsync(
                effectiveFilter,
                orderby,
                pagination.Limit,
                pagination.Offset,
                resource,
                select,
                expand,
                countValue,
                compute,
                format,
                bboxFilter,
                publicLayerId: publicLayerId, cancellationToken: effectiveToken);

            if (queryError != null)
            {
                return ODataUtilityService.CreateODataError(context, "InvalidQuery", queryError);
            }

            featureQuery = featureQuery with { AfterFeatureId = pageCursor.AfterObjectId };

            // Determine if we should use streaming. Base the decision on the originally
            // requested $top, not the server page-size-clamped pagination.Limit:
            // a request for a large page still streams the clamped page and emits an
            // @odata.nextLink, rather than falling back to the buffered handler.
            var requestedTop = topValue ?? pagination.Limit;
            // GeoParquet export must materialize the full page into a record batch, so it
            // routes through the buffered (non-streaming) handler rather than the
            // feature-by-feature JSON streamer.
            var parquetRequested = ODataUtilityService.IsParquetFormat(format);
            bool useStreaming = !parquetRequested
                && requestedTop > StreamingThreshold
                && string.IsNullOrWhiteSpace(expand);

            if (!useStreaming)
            {
                // For small result sets or when $expand is used, delegate to non-streaming handler
                var queryHandler = context.RequestServices.GetRequiredService<ODataQueryHandler>();
                if (applyTrackChangesPreference)
                {
                    ODataUtilityService.ApplyTrackChangesPreference(context);
                }

                return await queryHandler.HandleGetFeaturesNonStreamingAsync(
                    context,
                    layerId.Value,
                    filter,
                    select,
                    orderby,
                    topValue,
                    skipValue,
                    countValue,
                    expand,
                    pageCursor,
                    compute,
                    format,
                    deltaSince,
                    trackChangesRequested,
                    deltatoken,
                    deltaDefinition,
                    bboxFilter,
                    cancellationToken);
            }

            featureActivity = HonuaTelemetry.StartFeatureActivity(
                "query",
                HonuaTelemetry.Protocols.OData,
                publicLayerId.ToString(CultureInfo.InvariantCulture),
                context.TraceIdentifier);

            long? totalCount = null;
            var streamQuery = featureQuery;
            if (countValue == true)
            {
                totalCount = await featureReader.CountAsync(storageLayerId, featureQuery, effectiveToken);
            }
            else if (streamQuery.Limit.HasValue && streamQuery.Limit.Value < int.MaxValue)
            {
                // Fetch one extra row to compute @odata.nextLink without executing COUNT(*).
                streamQuery = streamQuery with { Limit = streamQuery.Limit.Value + 1 };
            }

            var axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
                _crsRegistry,
                resource.ReadSrid() ?? 4326,
                effectiveToken);

            // Set up streaming response. Leave Transfer-Encoding to the server: Kestrel chunks a body
            // without Content-Length itself, while an application-set header means the application
            // frames the chunks, so the JSON would go out unframed and a client could not tell a
            // whole body from a cut one.
            context.Response.ContentType = ODataUtilityService.GetODataContentType(context.Request, format);
            ODataCrsUtilities.SetFeatureResponseHeaders(context, resource.ReadSrid() ?? 4326);
            if (applyTrackChangesPreference)
            {
                ODataUtilityService.ApplyTrackChangesPreference(context);
            }

            var selectedFields = ODataUtilityService.ParseSelect(select);
            var includeContext = ODataUtilityService.ShouldIncludeContext(context.Request, format);
            var hiddenFields = resource.HiddenSchemaFieldNames();

            // Stream the OData response
            var featureStream = featureReader is IStreamingFeatureStore routedStreamingStore
                ? routedStreamingStore.StreamFeaturesAsync(storageLayerId, streamQuery, effectiveToken)
                : ReferenceEquals(featureReader, _featureReader)
                    ? _streamingFeatureStore.StreamFeaturesAsync(storageLayerId, streamQuery, effectiveToken)
                    : QueryAsStreamAsync(featureReader, storageLayerId, streamQuery, effectiveToken);
            await StreamODataFeaturesAsync(
                featureStream,
                new ODataFeatureStreamRequest
                {
                    Context = context,
                    LayerId = publicLayerId,
                    LayerSrid = resource.ReadSrid() ?? 4326,
                    AxisOrder = axisOrder,
                    Pagination = pagination,
                    RequestedTop = topValue,
                    SelectedFields = selectedFields,
                    HiddenFields = hiddenFields,
                    Filter = filter,
                    Select = select,
                    OrderBy = orderby,
                    Count = countValue,
                    Expand = expand,
                    UseSkipToken = useSkipToken,
                    Compute = compute,
                    Format = format,
                    TrackChangesRequested = trackChangesRequested,
                    DeltaToken = deltatoken,
                    DeltaState = deltaDefinition,
                    TotalCount = totalCount,
                    IncludeContext = includeContext,
                    ComputeExpressions = computeExpressions,
                    GeometryService = _geometryService,
                    PropertyTypes = includeContext ? ODataDynamicPropertyTypes.From(resource) : ODataDynamicPropertyTypes.None,
                    Ieee754Compatible = ODataProtocolHeaders.IsIeee754Compatible(context.Request, format)
                },
                effectiveToken);

            HonuaTelemetry.SetSuccess(featureActivity);
            return Results.Empty;
        }
        catch (OperationCanceledException)
            when (ODataUtilityService.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            Log.InvalidFeaturesQuery(_logger, layerId ?? 0, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return Results.Empty;
            }

            return ODataUtilityService.CreateODataError(context, "Forbidden", ex.Message, StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (ODataUtilityService.IsInvalidQueryException(ex))
        {
            Log.InvalidFeaturesQuery(_logger, layerId ?? 0, ex);
            var safeDetail = ExceptionMapper.Map(ex).Detail;
            HonuaTelemetry.RecordException(featureActivity, ex);
            if (context.Response.HasStarted)
            {
                // Response streaming has already started; abort the connection so HTTP/1.1
                // chunked framing terminates abnormally and clients detect truncation.
                context.Abort();
                return Results.Empty;
            }

            return ODataUtilityService.CreateODataError(context, "InvalidQuery", safeDetail);
        }
        // Intentional broad catch: request-handling boundary; already logged
        // (Log.FeaturesQueryFailed) and mapped to an OData-format 500 error (or an abort
        // if streaming already started).
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.FeaturesQueryFailed(_logger, layerId ?? 0, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            if (context.Response.HasStarted)
            {
                // Response streaming has already started; abort the connection so HTTP/1.1
                // chunked framing terminates abnormally and clients detect truncation.
                context.Abort();
                return Results.Empty;
            }

            return ODataUtilityService.CreateODataFailure(context, ex, "An error occurred processing the OData request");
        }
        finally
        {
            DeferredDisposal.Dispose(featureActivity);
        }
    }

    private static string? ValidateDeltaRequestQuery(IEnumerable<string> queryKeys)
    {
        foreach (var key in queryKeys)
        {
            if (key.Equals("$deltatoken", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("$top", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("$skip", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("$skiptoken", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return "Delta links are opaque. Do not append additional query options.";
        }

        return null;
    }

    public async Task<IResult> HandleGetFeaturesCountAsync(
        HttpContext context,
        int? layerId,
        [FromQuery(Name = "$filter")] string? filter = null,
        [FromQuery(Name = "$format")] string? format = null,
        CancellationToken cancellationToken = default)
    {
        // Not converted to a `using` declaration: featureActivity is intentionally created
        // partway through the try block (only once layer validation resolves the effective
        // layer id), and both the catch blocks (RecordException) and the finally need to
        // observe whatever value it holds - including null if validation short-circuited
        // before the activity was started.
        Activity? featureActivity = null;
        try
        {
            var queryValidation = ODataRequestValidation.ValidateAllowedParameters(
                context,
                _validationService,
                AllowedQueryParameters.FeaturesCount);
            if (queryValidation != null)
            {
                return queryValidation;
            }

            var formatValidation = ODataRequestValidation.ValidateFormat(context, _validationService, format);
            if (formatValidation != null)
            {
                return formatValidation;
            }

            if (!layerId.HasValue)
            {
                if (!TryResolveLayerIdFromFilter(filter, out var layerResolution))
                {
                    return ODataUtilityService.CreateODataError(
                        context,
                        "InvalidQueryOption",
                        layerResolution.ErrorMessage ?? "LayerId filter is required for Features $count.",
                        400);
                }

                layerId = layerResolution.LayerId;
            }

            var effectiveToken = ODataUtilityService.GetTimeoutAwareCancellationToken(context);
            var (streamingLayer, layerError) = await ValidateStreamingLayerAsync(context, layerId.Value, effectiveToken);
            if (layerError is not null)
            {
                return layerError;
            }

            var (layerValidation, storageLayerId, publicLayerId) = streamingLayer;
            var resource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, layerValidation.Resource!, effectiveToken).ConfigureAwait(false);
            var featureReader = await (_featureProviderResolver
                ?? throw new InvalidOperationException("Feature provider routing is not configured."))
                .ResolveReaderAsync(
                    layerValidation.Snapshot!,
                    layerValidation.Service,
                    resource,
                    layerValidation.Publication,
                    storageLayerId,
                    FeatureProviderReadOperation.Count,
                    effectiveToken).ConfigureAwait(false);

            var requestActivity = Activity.Current;
            requestActivity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OData);
            requestActivity?.SetTag(HonuaTelemetry.Tags.LayerId, publicLayerId.ToString(CultureInfo.InvariantCulture));

            featureActivity = HonuaTelemetry.StartFeatureActivity(
                "count",
                HonuaTelemetry.Protocols.OData,
                publicLayerId.ToString(CultureInfo.InvariantCulture),
                context.TraceIdentifier);

            var (featureQuery, queryError) = await _querySearchService.BuildFeatureQueryAsync(
                filter,
                null,
                null,
                null,
                resource,
                publicLayerId: publicLayerId, cancellationToken: effectiveToken);
            if (queryError != null)
            {
                return ODataUtilityService.CreateODataError(context, "InvalidQuery", queryError);
            }

            using var definitionFilterScope = LayerDefinitionFilterScope.Push(layerValidation.Publication);
            var count = await featureReader.CountAsync(storageLayerId, featureQuery, effectiveToken);

            ODataUtilityService.SetODataHeaders(context);
            HonuaTelemetry.SetSuccess(featureActivity, (int)Math.Min(count, int.MaxValue));
            return Results.Text(count.ToString(System.Globalization.CultureInfo.InvariantCulture), "text/plain");
        }
        catch (OperationCanceledException)
            when (ODataUtilityService.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            Log.InvalidFeaturesQuery(_logger, layerId ?? 0, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return ODataUtilityService.CreateODataError(context, "Forbidden", ex.Message, StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (ODataUtilityService.IsInvalidQueryException(ex))
        {
            Log.InvalidFeaturesQuery(_logger, layerId ?? 0, ex);
            var safeDetail = ExceptionMapper.Map(ex).Detail;
            HonuaTelemetry.RecordException(featureActivity, ex);
            return ODataUtilityService.CreateODataError(context, "InvalidQuery", safeDetail);
        }
        // Intentional broad catch: request-handling boundary; already logged
        // (Log.FeaturesQueryFailed) and mapped to an OData-format 500 error.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.FeaturesQueryFailed(_logger, layerId ?? 0, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return ODataUtilityService.CreateODataFailure(context, ex, "An error occurred processing the OData request");
        }
        finally
        {
            DeferredDisposal.Dispose(featureActivity);
        }
    }

    [RequiresPublishedLayerScope]
    private static async IAsyncEnumerable<Feature> QueryAsStreamAsync(
        IFeatureReader featureReader,
        int storageLayerId,
        FeatureQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var result = await featureReader.QueryAsync(storageLayerId, query, cancellationToken).ConfigureAwait(false);
        foreach (var feature in result.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return feature;
        }
    }

    private bool TryResolveLayerIdFromFilter(string? filter, out (int LayerId, string? ErrorMessage) result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(filter))
        {
            result = (0, "LayerId filter is required.");
            return false;
        }

        try
        {
            var parser = new Honua.Core.Queries.Filters.OData.ODataFilterParser();
            var expression = parser.ParseQueryFilter(filter);
            var layerIds = new HashSet<int>();
            if (!TryCollectLayerIds(expression, layerIds) || layerIds.Count != 1)
            {
                result = (0, "LayerId filter must specify a single layer.");
                return false;
            }

            result = (layerIds.First(), null);
            return true;
        }
        // Intentional broad catch: the OData filter parser can throw a variety of
        // syntax/format exceptions for a malformed $filter; already logged
        // (Log.LayerIdFilterResolutionFailed) and mapped to a caller-facing failure result.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.LayerIdFilterResolutionFailed(_logger, filter, ex);
            result = (0, InvalidLayerIdFilterMessage);
            return false;
        }
    }

    private static bool TryCollectLayerIds(
        Honua.Core.Queries.Filters.FilterExpression expression,
        HashSet<int> layerIds)
    {
        switch (expression)
        {
            case Honua.Core.Queries.Filters.BinaryExpression binary:
                if (binary.Operator is Honua.Core.Queries.Filters.BinaryOperator.And)
                {
                    return TryCollectLayerIds(binary.Left, layerIds) &&
                           TryCollectLayerIds(binary.Right, layerIds);
                }

                if (binary.Operator is Honua.Core.Queries.Filters.BinaryOperator.Or)
                {
                    return TryCollectAlternativeLayerIds(binary, layerIds);
                }

                if (binary.Operator is Honua.Core.Queries.Filters.BinaryOperator.Equal)
                {
                    if (TryExtractLayerId(binary.Left, binary.Right, layerIds))
                    {
                        return true;
                    }

                    if (TryExtractLayerId(binary.Right, binary.Left, layerIds))
                    {
                        return true;
                    }

                    return true;
                }

                return true;

            default:
                return true;
        }
    }

    private static bool TryCollectAlternativeLayerIds(
        Honua.Core.Queries.Filters.BinaryExpression expression,
        HashSet<int> layerIds)
    {
        var leftLayerIds = new HashSet<int>();
        var rightLayerIds = new HashSet<int>();
        if (!TryCollectLayerIds(expression.Left, leftLayerIds) ||
            !TryCollectLayerIds(expression.Right, rightLayerIds) ||
            !leftLayerIds.SetEquals(rightLayerIds))
        {
            return false;
        }

        layerIds.UnionWith(leftLayerIds);
        return true;
    }

    private static bool TryExtractLayerId(
        Honua.Core.Queries.Filters.FilterExpression left,
        Honua.Core.Queries.Filters.FilterExpression right,
        HashSet<int> layerIds)
    {
        if (left is Honua.Core.Queries.Filters.PropertyReference property &&
            property.PropertyName.Equals("LayerId", StringComparison.OrdinalIgnoreCase) &&
            right is Honua.Core.Queries.Filters.Literal literal &&
            TryParseLayerId(literal.Value, out var layerId))
        {
            layerIds.Add(layerId);
            return true;
        }

        return false;
    }

    private static bool TryParseLayerId(object? value, out int layerId)
    {
        layerId = default;
        if (value is null)
        {
            return false;
        }

        if (value is int intValue)
        {
            layerId = intValue;
            return true;
        }

        if (value is long longValue)
        {
            if (longValue < int.MinValue || longValue > int.MaxValue)
            {
                return false;
            }

            layerId = (int)longValue;
            return true;
        }

        if (value is double doubleValue)
        {
            // Intentional exact check: doubleValue is a literal parsed directly from the
            // $filter text (e.g. LayerId eq 5.0), not the result of floating-point
            // arithmetic, so testing for an exact whole number is well-defined here.
            if (!double.IsInteger(doubleValue))
            {
                return false;
            }

            if (doubleValue < int.MinValue || doubleValue > int.MaxValue)
            {
                return false;
            }

            layerId = (int)doubleValue;
            return true;
        }

        return false;
    }


    private static partial class Log
    {
        [LoggerMessage(EventId = 3020, Level = LogLevel.Warning, Message = "Invalid OData streaming features query for layer {LayerId}.")]
        public static partial void InvalidFeaturesQuery(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(EventId = 3021, Level = LogLevel.Error, Message = "OData streaming features query failed for layer {LayerId}.")]
        public static partial void FeaturesQueryFailed(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(EventId = 3024, Level = LogLevel.Debug, Message = "Failed to resolve a single LayerId from OData $filter expression '{Filter}'.")]
        public static partial void LayerIdFilterResolutionFailed(ILogger logger, string filter, Exception exception);
    }

    private readonly record struct StreamingLayer(
        LayerValidationHelpers.MetadataV2ValidationResult Validation,
        int StorageLayerId,
        int PublicLayerId);

    private static async Task<(StreamingLayer Layer, IResult? Error)> ValidateStreamingLayerAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken)
    {
        var validation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId,
            LayerValidationHelpers.ValidationProtocol.OData,
            requiredProtocol: ODataProtocol,
            cancellationToken: cancellationToken);
        if (!validation.IsValid)
        {
            return (default, validation.ErrorResult!);
        }

        var storageLayerId = ODataV2Lookups.ResolveStorageLayerId(
            validation.Snapshot!,
            validation.Publication,
            validation.Resource!);
        if (!storageLayerId.HasValue)
        {
            return (default, ODataUtilityService.CreateODataError(
                context,
                "InternalServerError",
                "Layer storage binding is not configured.",
                StatusCodes.Status500InternalServerError));
        }

        var publicLayerId = SharedLayerName.PublicNumber(validation.Snapshot, validation.Publication!, layerId);
        return (new StreamingLayer(validation, storageLayerId.Value, publicLayerId), null);
    }
}
