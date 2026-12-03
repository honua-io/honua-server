// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Infrastructure.Internal;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Protocols.GeoServices.MapServer;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Parsing;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerQueryHandler(
    FeatureServerQueryDependencies dependencies,
    ILogger<FeatureServerQueryHandler> logger) : IFeatureQueryDispatcher
{
    private static readonly IResult _streamingResult = new StreamingResult();
    private readonly IResourceValidator _resourceValidator = dependencies?.ResourceValidator
        ?? throw new ArgumentNullException(nameof(dependencies));
    private readonly IFeatureServerQueryServices _queryServices = dependencies.QueryServices;
    private readonly IFilterExpressionService _filterExpressionService = dependencies.FilterExpressionService;
    private readonly FeatureServerQueryExecutor _queryExecutor = dependencies.QueryExecutor;
    private readonly IQueryParameterAdapter<GeoServicesQueryRequest> _queryParameterAdapter = dependencies.QueryParameterAdapter;
    private readonly IQueryProcessor _queryProcessor = dependencies.QueryProcessor;
    private readonly IResponseCache _responseCache = dependencies.ResponseCache;
    private readonly IETagService _etagService = dependencies.ETagService;
    private readonly IDatumTransformationCatalog _datumTransformationCatalog = dependencies.DatumTransformationCatalog;
    private readonly CacheOptions _cacheOptions = dependencies.CacheOptions;
    private readonly ILogger<FeatureServerQueryHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private const int StreamingThreshold = 1000;
    private const string FeatureServerProtocol = "FeatureServer";
    private const string MapServerProtocol = "MapServer";
    private const string InvalidTimeParameterMessage = "Invalid time parameter.";
    private const string InvalidOutStatisticsJsonMessage = "outStatistics must be a valid JSON array.";

    private sealed record QueryLayerContext(
        MetadataV2Service Service,
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        int PublicLayerId,
        int StorageLayerId);

    public async Task<IResult> HandleQueryFeaturesAsync(
        string serviceId,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        HttpContext context,
        ICommonQueryValidator queryValidator,
        CancellationToken cancellationToken = default)
        => await HandleQueryFeaturesAsync(
            serviceId,
            layerId,
            values,
            context,
            queryValidator,
            requiredProtocol: null,
            cancellationToken)
            .ConfigureAwait(false);

    public async Task<IResult> HandleQueryFeaturesAsync(
        string serviceId,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        HttpContext context,
        ICommonQueryValidator queryValidator,
        string? requiredProtocol,
        CancellationToken cancellationToken = default)
    {
        if (!FeatureServerEndpoints.TryParseQueryParameters(values, out var queryParams, out var parseError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parseError ?? "Invalid query parameter."]);
        }

        return await HandleQueryFeaturesAsync(
            serviceId,
            layerId,
            queryParams,
            context,
            queryValidator,
            requiredProtocol,
            cancellationToken);
    }

    public async Task<IResult> HandleQueryFeaturesAsync(
        string serviceId,
        int layerId,
        QueryParameters queryParams,
        HttpContext context,
        ICommonQueryValidator queryValidator,
        CancellationToken cancellationToken = default)
        => await HandleQueryFeaturesAsync(
            serviceId,
            layerId,
            queryParams,
            context,
            queryValidator,
            requiredProtocol: null,
            cancellationToken)
            .ConfigureAwait(false);

    private async Task<(QueryLayerContext? Layer, IResult? Error)> ResolveQueryLayerContextV2Async(
        string serviceId,
        int layerId,
        HttpContext context,
        string? requiredProtocol,
        CancellationToken cancellationToken)
    {
        var resourceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            _resourceValidator,
            serviceId,
            layerId,
            context,
            _logger,
            requiredProtocol ?? FeatureServerProtocol,
            cancellationToken).ConfigureAwait(false);
        if (!resourceValidationResult.IsValid)
        {
            return (null, resourceValidationResult.ErrorResult!);
        }

        var service = resourceValidationResult.Service!;
        var publication = resourceValidationResult.Publication!;
        var resource = resourceValidationResult.Resource!;

        // Per-operation RBAC grants are consulted first; the coarse
        // AccessPolicy seam is the fallback when no grant matches. This is the
        // enforced read path wired to the resolver.
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            resource,
            service,
            AccessScope.Read,
            cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return (null, accessError);
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(publication, resource);
        if (!storageLayerId.HasValue)
        {
            return (null, StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer {layerId} is not bound to feature storage."));
        }

        return (new QueryLayerContext(
            service,
            publication,
            resource,
            publication.LayerIndex ?? layerId,
            storageLayerId.Value), null);
    }

    public async Task<(QueryResponse? Response, IResult? Error)> HandleServiceQueryLayerAsync(
        string serviceId,
        int layerId,
        QueryParameters queryParams,
        HttpContext context,
        ICommonQueryValidator queryValidator,
        string? requiredProtocol = null,
        CancellationToken cancellationToken = default)
    {
        // Not converted to a `using` declaration: featureActivity starts as null and is
        // reassigned once telemetry context is available further down, but using-declared
        // variables are read-only (CS1656) — the manual finally-dispose is required here.
        Activity? featureActivity = null;
        try
        {
            var hasWhereClause = !string.IsNullOrWhiteSpace(queryParams.Where);
            FeatureServerLog.QueryRequested(
                _logger,
                serviceId,
                layerId,
                hasWhereClause);

            var (layerContext, validationError) = await ResolveQueryLayerContextV2Async(
                serviceId,
                layerId,
                context,
                requiredProtocol,
                cancellationToken).ConfigureAwait(false);
            if (validationError != null)
            {
                return (null, validationError);
            }

            var queryLayer = layerContext!;
            var telemetryProtocol = ResolveTelemetryProtocol(requiredProtocol);
            var requestActivity = Activity.Current;
            requestActivity?.SetTag(HonuaTelemetry.Tags.Protocol, telemetryProtocol);
            requestActivity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
            requestActivity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(CultureInfo.InvariantCulture));

            featureActivity = HonuaTelemetry.StartFeatureActivity(
                "query",
                telemetryProtocol,
                layerId.ToString(CultureInfo.InvariantCulture),
                context.TraceIdentifier);
            featureActivity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

            var whereValidation = queryValidator.ValidateWhereClause(queryParams.Where);
            if (!whereValidation.IsValid)
            {
                var message = whereValidation.ErrorMessage ?? ErrorMessages.Validation.InvalidParameter;
                return (null, StandardErrorHelpers.CreateBadRequest(context,
                    ErrorMessages.Validation.InvalidParameter,
                    [message]));
            }

            var queryLimits = queryValidator.QueryLimits;

            var queryValidationResult = _queryServices.ValidateQueryLimits(queryParams);
            if (!queryValidationResult.IsValid)
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context,
                    "Query parameters exceed configured limits",
                    [queryValidationResult.ErrorMessage!]));
            }

            QueryParameters validatedParams = queryValidationResult.ValidatedParameters!;

            if (!TryValidateUnsupportedParameters(validatedParams, out var unsupportedError))
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context,
                    "Unsupported query parameters",
                    [unsupportedError!]));
            }

            if (!TryValidateSqlFormat(validatedParams, out var sqlFormatError))
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid sqlFormat",
                    [sqlFormatError!]));
            }

            // A having clause only filters aggregated groups, so reject it when no
            // outStatistics are present rather than silently ignoring it.
            if (!string.IsNullOrWhiteSpace(validatedParams.Having) &&
                string.IsNullOrWhiteSpace(validatedParams.OutStatistics))
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid having",
                    ["having requires outStatistics (and typically groupByFieldsForStatistics)."]));
            }

            var requestedFormat = validatedParams.FormatSpecified ? validatedParams.F : "json";
            if (!FeatureServerEndpoints.TryValidateOutputFormat(
                requestedFormat,
                FeatureServerEndpoints.JsonOnlyFormats,
                out _,
                out var formatError))
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    [formatError ?? "Output format is not supported."]));
            }

            var (query, outputSrid, preparationError) = await PrepareFeatureQueryAsync(
                context,
                queryLayer.Resource,
                validatedParams,
                queryLimits,
                "json",
                requiredProtocol,
                cancellationToken).ConfigureAwait(false);
            if (preparationError != null)
            {
                return (null, preparationError);
            }

            if (!query.HasValue)
            {
                return (null, StandardErrorHelpers.CreateInternalServerError(context, "Query execution failed"));
            }

            var response = await ExecuteJsonQueryResponseAsync(
                serviceId,
                layerId,
                queryLayer,
                validatedParams,
                queryParams.ResultRecordCount,
                query.Value,
                outputSrid,
                queryLimits,
                context,
                cancellationToken).ConfigureAwait(false);

            HonuaTelemetry.SetSuccess(featureActivity, CountResponseItems(response));
            return (response, null);
        }
        catch (ArgumentException ex)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            return (null, StandardErrorHelpers.CreateBadRequest(context, ErrorMessages.Validation.InvalidParameter));
        }
        catch (InvalidOperationException ex)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (ExceptionMapper.IsRetryableServiceUnavailable(ex))
            {
                return (null, StandardErrorHelpers.CreateFromException(context, ex));
            }

            return IsClientSafeInvalidOperation(ex)
                ? (null, StandardErrorHelpers.CreateBadRequest(context, ErrorMessages.Validation.InvalidParameter))
                : (null, StandardErrorHelpers.CreateInternalServerError(context, "Query execution failed"));
        }
        catch (NotSupportedException ex)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return (null, StandardErrorHelpers.CreateBadRequest(context, ErrorMessages.Validation.InvalidParameter));
        }
        catch (DbException ex) when (IsClientDataException(ex))
        {
            // Eval-time SQL data exceptions (e.g. division-by-zero or numeric
            // overflow in a `where` arithmetic expression, a bad CAST) are caused
            // by malformed client input, not a server fault. They surface only at
            // execution time, after up-front validation, so map their data-exception
            // SQL states to a structured 400 instead of letting them fall through to
            // the generic 500 path. Provider-agnostic via DbException.SqlState.
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return (null, StandardErrorHelpers.CreateBadRequest(context, ErrorMessages.Validation.InvalidParameter));
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return ExceptionMapper.IsRetryableServiceUnavailable(ex)
                ? (null, StandardErrorHelpers.CreateFromException(context, ex))
                : (null, StandardErrorHelpers.CreateInternalServerError(context, "Query execution failed"));
        }
        finally
        {
            DeferredDisposal.Dispose(featureActivity);
        }
    }

    public async Task<IResult> HandleQueryFeaturesAsync(
        string serviceId,
        int layerId,
        QueryParameters queryParams,
        HttpContext context,
        ICommonQueryValidator queryValidator,
        string? requiredProtocol,
        CancellationToken cancellationToken = default)
    {
        // Not converted to a `using` declaration: featureActivity starts as null and is
        // reassigned once telemetry context is available further down, but using-declared
        // variables are read-only (CS1656) — the manual finally-dispose is required here.
        Activity? featureActivity = null;
        try
        {
            var hasWhereClause = !string.IsNullOrWhiteSpace(queryParams.Where);
            FeatureServerLog.QueryRequested(
                _logger,
                serviceId,
                layerId,
                hasWhereClause);

            var (layerContext, validationError) = await ResolveQueryLayerContextV2Async(
                serviceId,
                layerId,
                context,
                requiredProtocol,
                cancellationToken).ConfigureAwait(false);
            if (validationError != null)
            {
                return validationError;
            }

            var queryLayer = layerContext!;
            var telemetryProtocol = ResolveTelemetryProtocol(requiredProtocol);
            var requestActivity = Activity.Current;
            requestActivity?.SetTag(HonuaTelemetry.Tags.Protocol, telemetryProtocol);
            requestActivity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
            requestActivity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(CultureInfo.InvariantCulture));

            featureActivity = HonuaTelemetry.StartFeatureActivity(
                "query",
                telemetryProtocol,
                layerId.ToString(CultureInfo.InvariantCulture),
                context.TraceIdentifier);
            featureActivity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);

            var whereValidation = queryValidator.ValidateWhereClause(queryParams.Where);
            if (!whereValidation.IsValid)
            {
                var message = whereValidation.ErrorMessage ?? ErrorMessages.Validation.InvalidParameter;
                return StandardErrorHelpers.CreateBadRequest(context,
                    ErrorMessages.Validation.InvalidParameter,
                    [message]);
            }

            var queryLimits = queryValidator.QueryLimits;

            // Apply limits enforcement
            var queryValidationResult = _queryServices.ValidateQueryLimits(queryParams);
            if (!queryValidationResult.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Query parameters exceed configured limits",
                    [queryValidationResult.ErrorMessage!]);
            }

            QueryParameters validatedParams = queryValidationResult.ValidatedParameters!;

            if (!TryValidateUnsupportedParameters(validatedParams, out var unsupportedError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Unsupported query parameters",
                    [unsupportedError!]);
            }

            if (!TryValidateSqlFormat(validatedParams, out var sqlFormatError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid sqlFormat",
                    [sqlFormatError!]);
            }

            var requestedFormat = FeatureServerEndpoints.ResolveRequestedQueryFormat(
                validatedParams,
                context.Request.Headers.Accept);

            if (!FeatureServerEndpoints.TryValidateOutputFormat(
                requestedFormat,
                FeatureServerEndpoints.FeatureServerQueryFormats,
                out var format,
                out var formatError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    [formatError ?? "Output format is not supported."]);
            }

            if (string.Equals(format, "geojson", StringComparison.OrdinalIgnoreCase) && validatedParams.ReturnM)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    ["GeoJSON output does not support returnM=true."]);
            }

            // f=pjson is byte-identical to f=json except for indentation. TryValidateOutputFormat
            // collapses pjson to json, so recover the pretty flag from the raw requested format
            // and indent the serialized JSON payload below.
            var prettyJson = string.Equals(requestedFormat?.Trim(), "pjson", StringComparison.OrdinalIgnoreCase);

            // returnCountOnly/returnIdsOnly/returnExtentOnly produce scalar/structural results,
            // not a GeoJSON FeatureCollection. The format validator allow-lists geojson for the
            // query operation, but these secondary modes cannot honor it — return a clean 400
            // rather than silently downgrading to an Esri-JSON 200.
            if (string.Equals(format, "geojson", StringComparison.OrdinalIgnoreCase) &&
                (validatedParams.ReturnCountOnly || validatedParams.ReturnIdsOnly || validatedParams.ReturnExtentOnly))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    ["f=geojson is not supported for returnCountOnly, returnIdsOnly, or returnExtentOnly queries."]);
            }

            // PBF and GeoParquet return a live stream, so they are not stored as a cached byte payload.
            var canCache = !format.Equals("pbf", StringComparison.OrdinalIgnoreCase) &&
                           !format.Equals("parquet", StringComparison.OrdinalIgnoreCase) &&
                           !ShouldBypassQueryResponseCache(validatedParams) &&
                           ResponseCacheUtilities.ShouldCache(context, _cacheOptions);
            var cacheTtl = canCache ? _cacheOptions.GetQueryTtlWithJitter() : TimeSpan.Zero;
            if (canCache && cacheTtl <= TimeSpan.Zero)
            {
                canCache = false;
            }

            string? cacheKey = null;

            string? GetCacheKey()
            {
                if (!canCache)
                {
                    return null;
                }

                return cacheKey ??= ResponseCacheUtilities.BuildFeatureServerKey(serviceId, layerId, context.Request);
            }

            async Task<IResult?> TryGetCachedResponseAsync()
            {
                var currentCacheKey = GetCacheKey();
                if (currentCacheKey is null)
                {
                    return null;
                }

                cacheKey = await _responseCache.BindKeyAsync(currentCacheKey, cancellationToken);
                var cached = await _responseCache.GetAsync<CachedResponse>(cacheKey, cancellationToken);
                return cached == null
                    ? null
                    : ResponseCacheUtilities.CreateResultFromCachedResponse(context, cached, _etagService);
            }

            async Task<IResult> CreateCachedResultAsync<T>(
                T response,
                JsonTypeInfo<T> typeInfo,
                string contentType)
            {
                var currentCacheKey = GetCacheKey();
                if (currentCacheKey is null)
                {
                    // f=pjson is JSON with indentation; re-indent the serialized payload rather
                    // than returning the compact Results.Json so pjson is not byte-identical to
                    // json.
                    if (prettyJson)
                    {
                        var prettyPayload = JsonReindenter.ToIndentedUtf8Bytes(
                            JsonSerializer.SerializeToUtf8Bytes(response, typeInfo));
                        return Results.Bytes(prettyPayload, contentType);
                    }

                    return Results.Json(response, typeInfo, contentType: contentType);
                }

                var payload = JsonSerializer.SerializeToUtf8Bytes(response, typeInfo);
                if (prettyJson)
                {
                    payload = JsonReindenter.ToIndentedUtf8Bytes(payload);
                }

                // Re-check admission at store time. Only headers already written on the
                // response are visible; a later middleware that sets Cache-Control is
                // not part of this check. Admission still requires an empty principal.
                if (!ResponseCacheUtilities.ShouldCache(context, _cacheOptions))
                {
                    return Results.Bytes(payload, contentType);
                }

                var cachedResponse = ResponseCacheUtilities.CreateCachedResponse(payload, contentType, _etagService);
                await _responseCache.SetAsync(currentCacheKey, cachedResponse, cacheTtl, cancellationToken);
                return ResponseCacheUtilities.CreateResultFromCachedResponse(context, cachedResponse, _etagService);
            }

            async Task<IResult> CreateCachedBytesResultAsync(byte[] payload, string contentType)
            {
                var currentCacheKey = GetCacheKey();
                if (currentCacheKey is null)
                {
                    return Results.Bytes(payload, contentType);
                }

                if (!ResponseCacheUtilities.ShouldCache(context, _cacheOptions))
                {
                    return Results.Bytes(payload, contentType);
                }

                var cachedResponse = ResponseCacheUtilities.CreateCachedResponse(payload, contentType, _etagService);
                await _responseCache.SetAsync(currentCacheKey, cachedResponse, cacheTtl, cancellationToken);
                return ResponseCacheUtilities.CreateResultFromCachedResponse(context, cachedResponse, _etagService);
            }

            async Task<IResult> CreateCachedMemoryResultAsync(ReadOnlyMemory<byte> payload, string contentType)
            {
                var currentCacheKey = GetCacheKey();
                if (currentCacheKey is null)
                {
                    return Results.Bytes(payload, contentType);
                }

                if (!ResponseCacheUtilities.ShouldCache(context, _cacheOptions))
                {
                    return Results.Bytes(payload, contentType);
                }

                var payloadArray = payload.ToArray();
                var cachedResponse = ResponseCacheUtilities.CreateCachedResponse(payloadArray, contentType, _etagService);
                await _responseCache.SetAsync(currentCacheKey, cachedResponse, cacheTtl, cancellationToken);
                return ResponseCacheUtilities.CreateResultFromCachedResponse(context, cachedResponse, _etagService);
            }

            // Ordinary reads look up before query preparation. Statistics reads defer
            // the lookup until field access has been checked. A miss falls through and
            // the bound key is reused on store.
            if (string.IsNullOrWhiteSpace(validatedParams.OutStatistics))
            {
                var earlyCached = await TryGetCachedResponseAsync().ConfigureAwait(false);
                if (earlyCached != null)
                {
                    return earlyCached;
                }
            }

            var (preparedQuery, outputSrid, preparationError) = await PrepareFeatureQueryAsync(
                context,
                queryLayer.Resource,
                validatedParams,
                queryLimits,
                format,
                requiredProtocol,
                cancellationToken).ConfigureAwait(false);
            if (preparationError != null)
            {
                return preparationError;
            }

            if (!preparedQuery.HasValue)
            {
                return StandardErrorHelpers.CreateInternalServerError(context, "Query execution failed");
            }

            var query = preparedQuery.Value;

            // Recover a client-requested Web Mercator alias outSR (e.g. 102100 -> 3857) so the JSON
            // response spatialReference echoes {wkid:102100, latestWkid:3857}. When an alias
            // echo applies the raw point fast path is skipped so the response flows through the
            // materialized formatter that carries the echo.
            var requestedOutSrAlias = await ResolveRequestedWebMercatorAliasAsync(validatedParams, outputSrid, cancellationToken).ConfigureAwait(false);

            if (SharedCacheResponse.ExcludeIfAdHocSpatial(context, query, validatedParams.Where))
            {
                canCache = false;
            }

            // A having clause filters aggregated groups, so it is only meaningful
            // alongside outStatistics. Reject it explicitly rather than silently
            // ignoring it on a non-statistics query.
            if (!string.IsNullOrWhiteSpace(validatedParams.Having) &&
                string.IsNullOrWhiteSpace(validatedParams.OutStatistics))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid having",
                    ["having requires outStatistics (and typically groupByFieldsForStatistics)."]);
            }

            // Handle statistics queries (outStatistics)
            if (!string.IsNullOrWhiteSpace(validatedParams.OutStatistics))
            {
                if (!TryParseStatisticsDefinitions(validatedParams.OutStatistics, queryLayer.Resource, out var statisticsDefs, out var statsError))
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Invalid outStatistics",
                        [statsError ?? InvalidOutStatisticsJsonMessage]);
                }

                ImmutableArray<string>? groupByFields = null;
                if (!string.IsNullOrWhiteSpace(validatedParams.GroupByFieldsForStatistics))
                {
                    if (!TryParseGroupByFields(validatedParams.GroupByFieldsForStatistics, queryLayer.Resource, out var parsedGroupBy, out var groupByError))
                    {
                        return StandardErrorHelpers.CreateBadRequest(context,
                            "Invalid groupByFieldsForStatistics",
                            [groupByError ?? "groupByFieldsForStatistics must contain valid field names."]);
                    }

                    groupByFields = parsedGroupBy;
                }

                var statisticsAccessError = await ValidateStatisticsFieldAccessAsync(
                    context, queryLayer.Resource, statisticsDefs, groupByFields, cancellationToken).ConfigureAwait(false);
                if (statisticsAccessError != null)
                {
                    return StandardErrorHelpers.CreateBadRequest(context, "Invalid statistics fields", [statisticsAccessError]);
                }

                ImmutableArray<HavingCondition>? havingConditions = null;
                if (!string.IsNullOrWhiteSpace(validatedParams.Having))
                {
                    if (!TryParseHavingConditions(validatedParams.Having, statisticsDefs, queryLayer.Resource, out var parsedHaving, out var havingError))
                    {
                        return StandardErrorHelpers.CreateBadRequest(context,
                            "Invalid having",
                            [havingError ?? "having clause could not be parsed."]);
                    }

                    havingConditions = parsedHaving;
                }

                // The aggregate result set's columns are the declared statistic
                // aliases plus the group-by fields, so orderByFields is resolved against
                // those declarations here rather than against the layer schema.
                if (!GeoServicesStatisticsOrderBy.TryResolve(
                        validatedParams.OrderByFields,
                        statisticsDefs,
                        groupByFields,
                        out var statisticsOrderBy,
                        out var statisticsOrderByError))
                {
                    return StandardErrorHelpers.CreateBadRequest(context,
                        "Invalid orderByFields",
                        [statisticsOrderByError ?? "orderByFields could not be parsed."]);
                }

                var statisticsLimit = StatisticsPageSize(queryParams.ResultRecordCount, queryLimits);
                var statisticsQuery = query with
                {
                    OutStatistics = statisticsDefs,
                    GroupByFields = groupByFields,
                    Having = havingConditions,
                    // One probe row distinguishes a full final page from a page with more results.
                    Limit = checked(statisticsLimit + 1),
                    Offset = query.Offset,
                    OrderBy = statisticsOrderBy.IsDefaultOrEmpty ? null : statisticsOrderBy,
                    Distinct = false
                };

                // Field access has been checked. A hit reuses the bound key; a miss
                // stores under that same key.
                var statisticsCached = await TryGetCachedResponseAsync().ConfigureAwait(false);
                if (statisticsCached != null)
                {
                    return statisticsCached;
                }

                var stopwatch = Stopwatch.StartNew();
                var statisticsRows = await _queryExecutor.QueryStatisticsAsync(
                    queryLayer.Service,
                    queryLayer.Resource,
                    queryLayer.Publication,
                    queryLayer.StorageLayerId,
                    statisticsQuery,
                    cancellationToken).ConfigureAwait(false);
                stopwatch.Stop();
                FeatureServerLog.QueryExecuted(_logger, "statistics", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);

                var statisticsExceeded = statisticsRows.Length > statisticsLimit;
                var boundedStatisticsRows = statisticsExceeded
                    ? statisticsRows[..statisticsLimit]
                    : statisticsRows;
                var statisticsResponse = BuildStatisticsResponse(
                    queryLayer.Resource, statisticsDefs, groupByFields, boundedStatisticsRows, statisticsExceeded);
                HonuaTelemetry.SetSuccess(featureActivity, statisticsResponse.Features!.Length);
                return await CreateCachedResultAsync(statisticsResponse, FeatureServerJsonContext.Default.QueryResponse, "application/json");
            }

            var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(queryLayer.Resource);

            // Esri parity: returnExtentOnly combined with returnCountOnly must return
            // {extent, count}, so the extent-only branch (which already emits both)
            // takes precedence over the count-only branch.
            if (validatedParams.ReturnCountOnly && !validatedParams.ReturnExtentOnly)
            {
                var stopwatch = Stopwatch.StartNew();
                var (count, countError) = await ResolveReturnCountAsync(
                    queryLayer.Service,
                    queryLayer.Resource,
                    queryLayer.Publication,
                    queryLayer.StorageLayerId,
                    query,
                    validatedParams,
                    queryLimits.MaxRecordCount,
                    cancellationToken).ConfigureAwait(false);
                if (countError is not null)
                {
                    return StandardErrorHelpers.CreateBadRequest(context, countError);
                }

                stopwatch.Stop();
                FeatureServerLog.QueryExecuted(_logger, "count", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);
                var safeCount = (int)Math.Min(count, int.MaxValue);
                HonuaTelemetry.SetSuccess(featureActivity, safeCount);

                // f=pbf must return a protobuf-encoded count (CountResult arm of the
                // FeatureCollectionPBuffer QueryResult oneof), mirroring the feature path;
                // otherwise the count branch silently degrades to JSON.
                if (string.Equals(format, "pbf", StringComparison.OrdinalIgnoreCase))
                {
                    var (countPayload, countContentType) = PbfQueryFormatter.FormatCountAsPbf(count);
                    return await CreateCachedBytesResultAsync(countPayload, countContentType);
                }

                var response = new QueryResponse
                {
                    Count = count,
                    Features = null
                };

                return await CreateCachedResultAsync(response, FeatureServerJsonContext.Default.QueryResponse, "application/json");
            }

            if (validatedParams.ReturnExtentOnly)
            {
                var stopwatch = Stopwatch.StartNew();
                var extent = await _queryExecutor.GetExtentAsync(
                    queryLayer.Service,
                    queryLayer.Resource,
                    queryLayer.Publication,
                    queryLayer.StorageLayerId,
                    query,
                    cancellationToken).ConfigureAwait(false);
                // Esri's returnExtentOnly response is {extent, count}; report the number of
                // features that contributed to the computed envelope alongside the extent.
                var extentCount = await _queryExecutor.CountAsync(
                    queryLayer.Service,
                    queryLayer.Resource,
                    queryLayer.Publication,
                    queryLayer.StorageLayerId,
                    query,
                    cancellationToken).ConfigureAwait(false);
                stopwatch.Stop();
                FeatureServerLog.QueryExecuted(_logger, "extent", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);
                extent ??= await ResolveExtentFallbackAsync(context, validatedParams, queryLayer.Resource, outputSrid, cancellationToken);
                HonuaTelemetry.SetSuccess(featureActivity, (int)Math.Min(extentCount, int.MaxValue));
                var extentInfo = extent.HasValue ? extent.Value.ToExtentInfo() : null;

                // f=pbf must return the ExtentCountResult arm of the FeatureCollectionPBuffer
                // QueryResult oneof (application/x-protobuf), mirroring the count path; otherwise
                // the extent branch silently degrades to JSON.
                if (string.Equals(format, "pbf", StringComparison.OrdinalIgnoreCase))
                {
                    var (extentPayload, extentContentType) = extentInfo is not null
                        ? PbfQueryFormatter.FormatExtentAsPbf(
                            extentInfo.Xmin,
                            extentInfo.Ymin,
                            extentInfo.Xmax,
                            extentInfo.Ymax,
                            extentInfo.SpatialReference.Wkid,
                            extentCount)
                        : PbfQueryFormatter.FormatEmptyExtentAsPbf(extentCount);
                    return await CreateCachedBytesResultAsync(extentPayload, extentContentType);
                }

                var response = new QueryResponse
                {
                    Extent = extentInfo,
                    Count = extentCount,
                    Features = null
                };

                return await CreateCachedResultAsync(response, FeatureServerJsonContext.Default.QueryResponse, "application/json");
            }

            if (validatedParams.ReturnIdsOnly)
            {
                // f=pbf must return the ObjectIdsResult arm of the FeatureCollectionPBuffer
                // QueryResult oneof (application/x-protobuf), mirroring the count path; the
                // JSON streaming writer cannot emit protobuf, so force materialization for pbf
                // and never take the streaming branch.
                var idsIsPbf = string.Equals(format, "pbf", StringComparison.OrdinalIgnoreCase);
                var idsEffectiveLimit = query.Limit ?? validatedParams.ObjectIds?.Length ?? queryLimits.DefaultRecordCount;
                var idsUseStreaming = !idsIsPbf && (!query.Limit.HasValue || idsEffectiveLimit > StreamingThreshold);
                if (idsUseStreaming)
                {
                    await _queryExecutor.StreamIdsAsync(
                        queryLayer.Service,
                        queryLayer.Resource,
                        queryLayer.Publication,
                        queryLayer.StorageLayerId,
                        query,
                        objectIdFieldName,
                        context,
                        cancellationToken);
                    return _streamingResult;
                }

                var stopwatch = Stopwatch.StartNew();
                long[] objectIds;
                var idsExceededTransferLimit = false;

                // A provider reader that cannot stream (federated ArcGIS REST) answers ids from
                // QueryObjectIdsAsync under a hard ceiling instead of materialising every full
                // feature with geometry. Other readers also use their ids-only path.
                var boundedIds = await _queryExecutor.TryQueryNonStreamingObjectIdsAsync(
                    queryLayer.Service,
                    queryLayer.Resource,
                    queryLayer.Publication,
                    queryLayer.StorageLayerId,
                    query,
                    cancellationToken).ConfigureAwait(false);
                if (boundedIds is { } bounded)
                {
                    objectIds = bounded.ObjectIds.ToArray();
                    idsExceededTransferLimit = bounded.ExceededTransferLimit;
                }
                else
                {
                    var probed = await _queryExecutor.QueryObjectIdsWithLimitProbeAsync(
                        new V2LayerQueryTarget
                        {
                            Service = queryLayer.Service,
                            Resource = queryLayer.Resource,
                            Publication = queryLayer.Publication,
                            StorageLayerId = queryLayer.StorageLayerId
                        },
                        query,
                        cancellationToken).ConfigureAwait(false);
                    objectIds = probed.ObjectIds.IsDefault ? [] : probed.ObjectIds.ToArray();
                    idsExceededTransferLimit = probed.ExceededTransferLimit;
                }

                stopwatch.Stop();
                FeatureServerLog.QueryExecuted(_logger, "ids", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);
                HonuaTelemetry.SetSuccess(featureActivity, objectIds.Length);

                if (idsIsPbf)
                {
                    if (idsExceededTransferLimit &&
                        (!validatedParams.ResultRecordCount.HasValue ||
                         validatedParams.ResultRecordCount.Value > FeatureServerQueryExecutor.MaxNonStreamingObjectIds))
                    {
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            $"returnIdsOnly with f=pbf exceeds the maximum non-streaming object ID limit ({FeatureServerQueryExecutor.MaxNonStreamingObjectIds}). Narrow the query, set resultRecordCount, or use f=json.");
                    }

                    var (idsPayload, idsContentType) = PbfQueryFormatter.FormatIdsAsPbf(objectIdFieldName, objectIds);
                    return await CreateCachedBytesResultAsync(idsPayload, idsContentType);
                }

                var response = new QueryResponse
                {
                    ObjectIdFieldName = objectIdFieldName,
                    ObjectIds = objectIds,
                    ExceededTransferLimit = idsExceededTransferLimit,
                    Features = null
                };

                return await CreateCachedResultAsync(response, FeatureServerJsonContext.Default.QueryResponse, "application/json");
            }

            var effectiveLimit = query.Limit ?? validatedParams.ObjectIds?.Length ?? queryLimits.DefaultRecordCount;
            var isPbf = string.Equals(format, "pbf", StringComparison.OrdinalIgnoreCase);
            var isFgb = string.Equals(format, "fgb", StringComparison.OrdinalIgnoreCase);
            var isGeobuf = string.Equals(format, "geobuf", StringComparison.OrdinalIgnoreCase);
            var isParquet = string.Equals(format, "parquet", StringComparison.OrdinalIgnoreCase);
            var isArrow = string.Equals(format, "arrow", StringComparison.OrdinalIgnoreCase);
            // Esri coordinate quantization applies to GeoServices JSON and PBF. Parse it
            // before choosing streaming so both encoders receive the same transform.
            var isGeoJson = string.Equals(format, "geojson", StringComparison.OrdinalIgnoreCase);
            var isEsriJson = !isPbf && !isFgb && !isGeobuf && !isParquet && !isArrow && !isGeoJson;
            var hasUnknownRequestedFields = !string.IsNullOrWhiteSpace(validatedParams.OutFields) &&
                validatedParams.OutFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(field => !queryLayer.Resource.SchemaFields.Any(schemaField =>
                        schemaField.Name.Equals(field, StringComparison.OrdinalIgnoreCase)));
            QuantizationTransform? quantizationTransform = null;
            if ((isEsriJson || isPbf) &&
                !FeatureQuantizer.TryParse(validatedParams.QuantizationParameters, out quantizationTransform, out var quantizationError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, quantizationError ?? "Invalid quantizationParameters.");
            }

            // quantization must post-process the materialized featureSet for JSON, so route JSON
            // through the materialized path instead of the streaming writer. PBF applies
            // quantization per feature inside PbfQueryFormatter and streams into a bounded spool
            // whenever Z/M detection and runtime-field discovery are not needed.
            var usePbfStreaming = isPbf && CanStreamPbf(queryLayer.Resource, validatedParams, effectiveLimit);
            var useParquetStreaming = isParquet && CanStreamParquet(queryLayer.Resource, validatedParams, effectiveLimit);
            var useStreaming = usePbfStreaming || useParquetStreaming || (effectiveLimit > StreamingThreshold && !isPbf && !isFgb && !isGeobuf && !isParquet && !isArrow
                && quantizationTransform is null
                // The materialized formatter discovers runtime fields (notably the
                // returnDistance column) and emits pjson/102100 aliases consistently.
                && !prettyJson
                && requestedOutSrAlias is null
                && !validatedParams.ReturnDistance
                && !hasUnknownRequestedFields
                && !validatedParams.ReturnDistinctValues);

            var fileRequest = new UnpagedFileRequest
            {
                Layer = queryLayer,
                ServiceId = serviceId,
                Query = query,
                RequestedParams = queryParams,
                Format = format
            };
            var truncation = await FindUnpagedFileTruncationAsync(fileRequest, cancellationToken).ConfigureAwait(false);
            if (truncation is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Result exceeds one page", [truncation]);
            }

            if (!useStreaming)
            {
                if (isFgb)
                {
                    if (validatedParams.ReturnDistinctValues)
                    {
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            "Unsupported query parameters",
                            ["returnDistinctValues is not supported when f=fgb."]);
                    }

                    if (!await _queryExecutor.SupportsFlatGeobufOutputAsync(
                            queryLayer.Service,
                            queryLayer.Resource,
                            queryLayer.Publication,
                            queryLayer.StorageLayerId,
                            cancellationToken).ConfigureAwait(false))
                    {
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            "Unsupported output format",
                            ["Output format 'fgb' is not supported by the configured feature store."]);
                    }

                    var fgbStopwatch = Stopwatch.StartNew();
                    var flatGeobufPayload = await _queryExecutor.QueryFlatGeobufWithValidationAsync(
                        queryLayer.Service,
                        queryLayer.Resource,
                        queryLayer.Publication,
                        queryLayer.StorageLayerId,
                        query,
                        cancellationToken).ConfigureAwait(false);
                    fgbStopwatch.Stop();
                    FeatureServerLog.QueryExecuted(_logger, "query_fgb", serviceId, layerId, fgbStopwatch.Elapsed.TotalMilliseconds);

                    var payload = flatGeobufPayload ?? [];
                    // A valid empty FlatGeobuf file still has header bytes. The encoded
                    // store contract carries no row count, so do not infer one from length.
                    HonuaTelemetry.SetSuccess(featureActivity);

                    return await CreateCachedBytesResultAsync(payload, "application/vnd.flatgeobuf");
                }

                if (isGeobuf)
                {
                    if (validatedParams.ReturnDistinctValues)
                    {
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            "Unsupported query parameters",
                            ["returnDistinctValues is not supported when f=geobuf."]);
                    }

                    if (!await _queryExecutor.SupportsGeobufOutputAsync(
                            queryLayer.Service,
                            queryLayer.Resource,
                            queryLayer.Publication,
                            queryLayer.StorageLayerId,
                            cancellationToken).ConfigureAwait(false))
                    {
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            "Unsupported output format",
                            ["Output format 'geobuf' is not supported by the configured feature store."]);
                    }

                    var geobufStopwatch = Stopwatch.StartNew();
                    var geobufPayload = await _queryExecutor.QueryGeobufWithValidationAsync(
                        queryLayer.Service,
                        queryLayer.Resource,
                        queryLayer.Publication,
                        queryLayer.StorageLayerId,
                        query,
                        cancellationToken).ConfigureAwait(false);
                    geobufStopwatch.Stop();
                    FeatureServerLog.QueryExecuted(_logger, "query_geobuf", serviceId, layerId, geobufStopwatch.Elapsed.TotalMilliseconds);

                    var payload = geobufPayload ?? [];
                    FeatureServerLog.QueryCompleted(_logger, serviceId, layerId, payload.Length > 0 ? 1 : 0, payload.Length > 0 ? 1 : 0);
                    HonuaTelemetry.SetSuccess(featureActivity, payload.Length > 0 ? 1 : 0);

                    return await CreateCachedBytesResultAsync(payload, "application/geobuf");
                }

                // PARQUET/ARROW are encoded entirely in managed code from the
                // materialized QueryResult<Feature> (GeoParquetFeatureWriter /
                // GeoArrow formatter), NOT by a store-native encoder — so unlike
                // FGB/GEOBUF they do not depend on the resolved store implementing
                // IFlatGeobufFeatureStore. Every IFeatureReader can materialize
                // features (QueryWithValidationAsync below), so gating parquet/arrow
                // on the FlatGeobuf marker incorrectly returned HTTP 400 for the
                // entire source-backed (provider-routed) FeatureServer surface,
                // whose storage-mapped reader omits that marker even though the
                // underlying PostGIS table fully supports GeoParquet export.
                // The earlier 500-leak this guard protected against was the generic
                // formatter throwing on a non-materializing store; parquet/arrow do
                // not hit that path, so no marker check is required here.

                string[]? outFields;
                if (string.IsNullOrEmpty(validatedParams.OutFields))
                {
                    outFields = null;
                }
                else
                {
                    var parsed = validatedParams.OutFields
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(f => f.Trim())
                        .Where(f => f.Length > 0)
                        .ToArray();
                    // An input that collapses to an empty array after parsing (e.g. "outFields=,,")
                    // must be treated as "all fields" per Esri semantics, NOT as "no fields".
                    outFields = parsed.Length == 0 ? null : parsed;
                }
                var shouldApplyDistinct = validatedParams.ReturnDistinctValues && outFields is { Length: > 0 };
                var distinctObjectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(queryLayer.Resource);
                var suppressDistinctObjectId = shouldApplyDistinct &&
                    !outFields!.Any(field => field.Equals(distinctObjectIdFieldName, StringComparison.OrdinalIgnoreCase));

                // The raw point fast path emits a pre-serialized compact JSON payload; f=pjson
                // needs indentation, so skip the fast path and fall through to the materialized
                // formatter where the pretty flag is honored.
                if (quantizationTransform is null &&
                    !prettyJson &&
                    requestedOutSrAlias is null &&
                    CanUseRawGeoServicesPointFastPath(queryLayer.Resource, validatedParams, query, outputSrid, format) &&
                    await _queryExecutor.SupportsRawGeoServicesPointOutputAsync(
                        queryLayer.Service,
                        queryLayer.Resource,
                        queryLayer.Publication,
                        queryLayer.StorageLayerId,
                        cancellationToken).ConfigureAwait(false))
                {
                    var rawStopwatch = Stopwatch.StartNew();
                    var (payload, featureCount) = await _queryExecutor.QueryRawGeoServicesPointJsonWithValidationAsync(
                        queryLayer.Service,
                        queryLayer.Resource,
                        queryLayer.Publication,
                        queryLayer.StorageLayerId,
                        query,
                        validatedParams.ReturnGeometry,
                        outputSrid,
                        cancellationToken).ConfigureAwait(false);
                    rawStopwatch.Stop();
                    FeatureServerLog.QueryExecuted(_logger, "query_raw_geoservices", serviceId, layerId, rawStopwatch.Elapsed.TotalMilliseconds);
                    FeatureServerLog.QueryCompleted(_logger, serviceId, layerId, featureCount, featureCount);
                    HonuaTelemetry.SetSuccess(featureActivity, featureCount);

                    return await CreateCachedMemoryResultAsync(payload, "application/json");
                }

                // Providers that advertise distinct-before-pagination receive a one-row
                // probe after the requested page. Other providers scan a bounded window
                // and de-duplicate in memory. A scan that hits the cap is a client error,
                // not an open-ended HasMoreResults loop.
                var providerAppliesDistinct = shouldApplyDistinct && await _queryExecutor.SupportsDistinctValuesAsync(
                    queryLayer.Service,
                    queryLayer.Resource,
                    queryLayer.Publication,
                    queryLayer.StorageLayerId,
                    cancellationToken).ConfigureAwait(false);
                var distinctScanLimit = checked((query.Limit ?? queryLimits.MaxRecordCount) + 1);
                var distinctFallbackCap = DistinctFallbackScanCap(queryLimits.MaxRecordCount);
                var queryForExecution = BuildDistinctExecutionQuery(
                    query,
                    shouldApplyDistinct,
                    providerAppliesDistinct,
                    distinctScanLimit,
                    distinctFallbackCap);
                var queryStopwatch = Stopwatch.StartNew();
                // Pass the authenticated caller so plugin computed-field providers can
                // scope derived values per-actor. Projection inside the executor is a no-op unless
                // the Enterprise plugin SDK is licensed, enabled, and a provider is registered.
                QueryResult<Feature> result = await _queryExecutor.QueryWithValidationAsync(
                    queryLayer.Service,
                    queryLayer.Resource,
                    queryLayer.Publication,
                    queryLayer.StorageLayerId,
                    queryForExecution,
                    context.User?.Identity?.Name,
                    cancellationToken).ConfigureAwait(false);
                queryStopwatch.Stop();
                var queryOperation = isParquet ? "query_parquet" : isArrow ? "query_arrow" : "query";
                FeatureServerLog.QueryExecuted(_logger, queryOperation, serviceId, layerId, queryStopwatch.Elapsed.TotalMilliseconds);

                if (shouldApplyDistinct)
                {
                    if (!providerAppliesDistinct && result.Items.Length > distinctFallbackCap)
                    {
                        return StandardErrorHelpers.CreateBadRequest(context, DistinctScanExceededMessage);
                    }

                    var distinctScanTruncated = providerAppliesDistinct && result.Items.Length >= distinctScanLimit;
                    result = ApplyDistinctValues(result, outFields!);
                    result = ApplyPaginationWindow(
                        result,
                        offset: providerAppliesDistinct ? null : query.Offset,
                        limit: query.Limit,
                        scanTruncated: distinctScanTruncated);
                    if (FindDistinctFileTruncation(fileRequest, result) is { } distinctTruncation)
                    {
                        return StandardErrorHelpers.CreateBadRequest(context, "Result exceeds one page", [distinctTruncation]);
                    }
                }

                (object? formattedResponse, string? contentType) = await _queryServices.FormatQueryResultAsync(
                    result,
                    queryLayer.Resource,
                    format,
                    validatedParams.ReturnGeometry,
                    outputSrid,
                    validatedParams.ReturnZ,
                    validatedParams.ReturnM,
                    validatedParams.GeometryPrecision,
                    validatedParams.MaxAllowableOffset,
                    outFields,
                    suppressObjectId: suppressDistinctObjectId,
                    returnCentroid: validatedParams.ReturnCentroid,
                    requestedOutputSrid: requestedOutSrAlias,
                    quantizationTransform: quantizationTransform);

                FeatureServerLog.QueryCompleted(_logger, serviceId, layerId, result.Items.Length, result.TotalCount);
                HonuaTelemetry.SetSuccess(featureActivity, result.Items.Length);

                if (formattedResponse is IResult binaryResult)
                {
                    return binaryResult;
                }

                if (isArrow)
                {
                    return await CreateCachedBytesResultAsync(
                        (byte[])formattedResponse!,
                        contentType ?? "application/vnd.apache.arrow.stream");
                }

                if (quantizationTransform is not null && formattedResponse is QueryResponse quantizableResponse)
                {
                    formattedResponse = FeatureQuantizer.Apply(quantizableResponse, quantizationTransform);
                }

                return format.ToLowerInvariant() switch
                {
                    "geojson" => await CreateCachedResultAsync(
                        (GeoJsonFeatureSet)formattedResponse!,
                        FeatureServerJsonContext.Default.GeoJsonFeatureSet,
                        contentType ?? "application/geo+json"),
                    _ => await CreateCachedResultAsync(
                        (QueryResponse)formattedResponse!,
                        FeatureServerJsonContext.Default.QueryResponse,
                        contentType ?? "application/json")
                };
            }

            await ExecuteStreamingQueryAsync(
                queryLayer,
                new StreamingQueryDispatch
                {
                    UsePbfStreaming = usePbfStreaming,
                    UseParquetStreaming = useParquetStreaming,
                    Query = query,
                    ValidatedParams = validatedParams,
                    OutputSrid = outputSrid,
                    RequestedOutputSrid = requestedOutSrAlias,
                    QuantizationTransform = quantizationTransform,
                    Context = context,
                    Format = format
                },
                cancellationToken).ConfigureAwait(false);

            HonuaTelemetry.SetSuccess(featureActivity);
            return _streamingResult;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Honua.Core.Exceptions.ResourceNotFoundException ex)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (context.Response.HasStarted)
            {
                return _streamingResult;
            }

            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (Honua.Core.Exceptions.ValidationException ex)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (context.Response.HasStarted)
            {
                return _streamingResult;
            }

            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (GeoParquetLimitExceededException)
        {
            return StandardErrorHelpers.CreatePayloadTooLarge(context, GeoParquetLimitExceededException.ClientMessage);
        }
        catch (InvalidOperationException ex)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (context.Response.HasStarted)
            {
                return _streamingResult;
            }

            if (ExceptionMapper.IsRetryableServiceUnavailable(ex))
            {
                return StandardErrorHelpers.CreateFromException(context, ex);
            }

            if (string.Equals(ex.Message, GeoParquetFeatureWriter.CoordinateEpochOutputUnsupportedMessage, StringComparison.Ordinal))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context, GeoParquetFeatureWriter.CoordinateEpochOutputUnsupportedMessage);
            }

            if (IsClientSafeInvalidOperation(ex))
            {
                return StandardErrorHelpers.CreateBadRequest(context, ErrorMessages.Validation.InvalidParameter);
            }

            return StandardErrorHelpers.CreateInternalServerError(context, "Query execution failed");
        }
        catch (NotSupportedException ex)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (context.Response.HasStarted)
            {
                return _streamingResult;
            }

            return StandardErrorHelpers.CreateBadRequest(context, ErrorMessages.Validation.InvalidParameter);
        }
        catch (DbException ex) when (IsClientDataException(ex))
        {
            // Eval-time SQL data exceptions (division/mod-by-zero, numeric overflow,
            // invalid LOG/POWER/SQRT argument, bad CAST) raised by client `where`
            // arithmetic are malformed-input errors surfacing only at execution time.
            // Map their SQLSTATE class-22 codes to a structured 400 rather than 500.
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (context.Response.HasStarted)
            {
                return _streamingResult;
            }

            return StandardErrorHelpers.CreateBadRequest(context, ErrorMessages.Validation.InvalidParameter);
        }
        catch (ParquetRuntimeUnavailableException ex)
        {
            // f=parquet requested on a runtime image that cannot load the native
            // ParquetSharp Arrow encoder (glibc-only; absent on Alpine/musl). Return a
            // clean 501 capability response instead of letting the native-load failure
            // surface as an unhandled 500.
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (context.Response.HasStarted)
            {
                return _streamingResult;
            }

            return StandardErrorHelpers.CreateNotImplemented(context, ParquetRuntimeUnavailableException.CapabilityMessage);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 (or the already-started
        // streaming result) rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FeatureServerLog.QueryFailed(_logger, serviceId, layerId, ex.Message, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);

            if (context.Response.HasStarted)
            {
                return _streamingResult;
            }

            return ExceptionMapper.IsRetryableServiceUnavailable(ex)
                ? StandardErrorHelpers.CreateFromException(context, ex)
                : StandardErrorHelpers.CreateInternalServerError(context, "Query execution failed");
        }
        finally
        {
            DeferredDisposal.Dispose(featureActivity);
        }
    }

    private static bool CanUseRawGeoServicesPointFastPath(
        MetadataV2Object resource,
        QueryParameters parameters,
        FeatureQuery query,
        int? outputSrid,
        string format)
    {
        if (!string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (resource.ReadGeometryType() != MetadataV2GeometryType.Point)
        {
            return false;
        }

        if (!parameters.ReturnGeometry ||
            parameters.ReturnZ ||
            parameters.ReturnM ||
            parameters.ReturnCentroid ||
            parameters.ReturnDistance ||
            parameters.ReturnDistinctValues ||
            parameters.GeometryPrecision.HasValue ||
            parameters.MaxAllowableOffset.HasValue ||
            parameters.NearestCount.HasValue)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(parameters.OutFields) &&
            !parameters.OutFields.Trim().Equals("*", StringComparison.Ordinal))
        {
            return false;
        }

        if (query.OutFields.HasValue && !query.OutFields.Value.IsDefaultOrEmpty)
        {
            return false;
        }

        var layerSrid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        if (outputSrid.HasValue && outputSrid.Value != layerSrid)
        {
            return false;
        }

        return true;
    }

    internal static bool ShouldBypassQueryResponseCache(QueryParameters parameters)
        => !string.IsNullOrWhiteSpace(parameters.Geometry) ||
           !string.IsNullOrWhiteSpace(parameters.GeometryType) ||
           parameters.NearestCount.HasValue ||
           parameters.Distance.HasValue ||
           !string.IsNullOrWhiteSpace(parameters.Units) ||
           parameters.ReturnDistance ||
           !string.IsNullOrWhiteSpace(parameters.SpatialRel) ||
           IsNonDefaultGdbVersion(parameters.GdbVersion);

    // Same default as FeatureServerVersioning: blank or sde.default only.
    private static bool IsNonDefaultGdbVersion(string? gdbVersion)
        => !string.IsNullOrWhiteSpace(gdbVersion) &&
           !gdbVersion.Trim().Equals("sde.default", StringComparison.OrdinalIgnoreCase);

    private async Task<(FeatureQuery? Query, int? OutputSrid, IResult? Error)> PrepareFeatureQueryAsync(
        HttpContext context,
        MetadataV2Object resource,
        QueryParameters validatedParams,
        QueryLimits queryLimits,
        string format,
        string? requiredProtocol,
        CancellationToken cancellationToken)
    {
        // MapServer advertises the map/cache CRS; source storage CRS is separately
        // exposed by sourceSpatialReference. FeatureServer keeps its layer default.
        int? mapSpatialReference = string.Equals(requiredProtocol, MapServerProtocol, StringComparison.OrdinalIgnoreCase)
            ? MapServerEndpoints.CachedMapSpatialReferenceId
            : null;
        GeoServicesGeometry? parsedGeometry = null;
        if (!GeoServicesGeometryParser.TryParseGeoServicesGeometry(validatedParams.Geometry, validatedParams.GeometryType, out parsedGeometry, out var geometryError))
        {
            return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                ErrorMessages.Validation.InvalidGeometryParameter,
                [geometryError ?? "Geometry parameter is invalid."]));
        }

        var inputSrid = await _queryServices.ResolveSridAsync(validatedParams.InSr, parsedGeometry?.SpatialReference, cancellationToken).ConfigureAwait(false);
        var inputSridDecision = DecideMissingInputSrid(
            validatedParams.InSrSpecified,
            inputSrid,
            parsedGeometry?.SpatialReference);
        if (inputSridDecision == MissingInputSridDecision.RejectInSr)
        {
            return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid input spatial reference",
                [CreateSpatialReferenceErrorMessage("inSR", validatedParams.InSr)]));
        }

        if (inputSridDecision == MissingInputSridDecision.RejectGeometrySpatialReference)
        {
            return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid input spatial reference",
                [CreateSpatialReferenceErrorMessage(
                    "geometry.spatialReference",
                    DescribeUnresolvableGeometrySpatialReference(parsedGeometry?.SpatialReference))]));
        }

        if (parsedGeometry != null && inputSridDecision == MissingInputSridDecision.FallBackToLayer)
        {
            inputSrid = mapSpatialReference ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        }

        if (parsedGeometry != null && inputSrid.HasValue)
        {
            var queryGeometrySpatialReference = ResolveAreaLimitSpatialReference(resource, parsedGeometry, inputSrid.Value);

            var geometryValidationResult = ValidateGeometryCoordinates(parsedGeometry, queryGeometrySpatialReference);
            if (!geometryValidationResult.IsValid)
            {
                return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                    ErrorMessages.Validation.InvalidGeometryParameter,
                    [geometryValidationResult.ErrorMessage!]));
            }

            if (queryLimits.MaxBboxAreaSqKm > 0)
            {
                var areaLimitResult = ValidateBboxAreaLimit(parsedGeometry, queryGeometrySpatialReference, queryLimits.MaxBboxAreaSqKm);
                if (!areaLimitResult.IsValid)
                {
                    return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                        "Query parameters exceed configured limits",
                        [areaLimitResult.ErrorMessage!]));
                }
            }
        }

        var outputSrid = await _queryServices.ResolveSridAsync(validatedParams.OutSr, null, cancellationToken).ConfigureAwait(false);
        if (validatedParams.OutSrSpecified && !outputSrid.HasValue)
        {
            return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid output spatial reference",
                [CreateSpatialReferenceErrorMessage("outSR", validatedParams.OutSr)]));
        }

        // Vertical (geoid/ellipsoidal) datum transformations are not yet supported. When
        // outSR carries a vertical CS (vcsWkid), fail explicitly rather than silently
        // ignoring the vertical component and returning horizontally-only reprojected Z.
        if (VerticalCoordinateSystemHelpers.RequestsVerticalTransform(validatedParams.OutSr))
        {
            return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                "Unsupported vertical transformation",
                ["outSR specifies a vertical coordinate system (vcsWkid); vertical datum transformations are not supported."]));
        }

        var wgs84Srid = SpatialReference.WGS84.Wkid;
        var requiresGeoJsonOutput = string.Equals(format, "geojson", StringComparison.OrdinalIgnoreCase)
            && !validatedParams.ReturnCountOnly
            && !validatedParams.ReturnExtentOnly
            && !validatedParams.ReturnIdsOnly;

        if (requiresGeoJsonOutput)
        {
            if (outputSrid.HasValue && outputSrid.Value != wgs84Srid)
            {
                return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                    "GeoJSON output only supports EPSG:4326 (WGS84)."));
            }

            outputSrid ??= wgs84Srid;
        }

        var isCloudNativeFormat = string.Equals(format, "parquet", StringComparison.OrdinalIgnoreCase)
            || string.Equals(format, "arrow", StringComparison.OrdinalIgnoreCase);
        var requiresCloudNativeGeometry = isCloudNativeFormat
            && !validatedParams.ReturnCountOnly
            && !validatedParams.ReturnExtentOnly
            && !validatedParams.ReturnIdsOnly
            && validatedParams.ReturnGeometry
            && resource.ReadGeometryType() != MetadataV2GeometryType.None
            && string.IsNullOrWhiteSpace(validatedParams.OutStatistics);
        if (requiresCloudNativeGeometry)
        {
            var formatLabel = string.Equals(format, "parquet", StringComparison.OrdinalIgnoreCase)
                ? "GeoParquet"
                : "GeoArrow";

            if (validatedParams.ReturnM)
            {
                return (null, null, StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"{formatLabel} output does not support returnM=true. GeoParquet 1.1.0 only supports XY and XYZ geometries."));
            }

            if (outputSrid.HasValue && outputSrid.Value != wgs84Srid)
            {
                // GeoParquet emits a PROJJSON `crs` for any SRID with a resolvable definition;
                // GeoArrow does not yet carry non-4326 CRS metadata. Reject a
                // non-resolvable GeoParquet SRID up-front with a precise error rather than
                // letting the shared writer throw deeper in the pipeline.
                var isParquet = string.Equals(format, "parquet", StringComparison.OrdinalIgnoreCase);
                if (!isParquet)
                {
                    return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                        $"{formatLabel} output does not yet support non-4326 outSR. CRS metadata cannot be written correctly for the requested spatial reference."));
                }

                if (!GeoParquetProjJsonCatalog.IsSupported(outputSrid.Value))
                {
                    return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                        $"GeoParquet output does not support outSR {outputSrid.Value}: no PROJJSON CRS definition is resolvable for this spatial reference."));
                }
            }

            outputSrid ??= wgs84Srid;
        }

        outputSrid ??= mapSpatialReference;

        FilterExpression? filterExpression = null;
        if (!string.IsNullOrWhiteSpace(validatedParams.Where))
        {
            var parseResult = _filterExpressionService.Parse(FilterLanguage.GeoServicesSql, validatedParams.Where);
            if (!parseResult.IsSuccess)
            {
                return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                    ErrorMessages.Validation.InvalidParameter,
                    [parseResult.ErrorMessage ?? "Invalid filter syntax."]));
            }

            filterExpression = parseResult.Expression;
            if (filterExpression != null && IsNoOpFilterExpression(filterExpression))
            {
                filterExpression = null;
            }

            if (filterExpression != null && !FilterExpressionHelpers.IsBooleanFilterExpression(filterExpression))
            {
                return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                    ErrorMessages.Validation.InvalidParameter,
                    ["Invalid where clause."]));
            }
        }

        FilterExpression? temporalExpression = null;
        if (!string.IsNullOrWhiteSpace(validatedParams.Time))
        {
            try
            {
                temporalExpression = GeoServicesTemporalQueryBuilder.BuildTemporalExpression(
                    validatedParams.Time,
                    validatedParams.TimeRelation,
                    resource);
            }
            catch (ArgumentException)
            {
                return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                    ErrorMessages.Validation.InvalidParameter,
                    [InvalidTimeParameterMessage]));
            }
        }

        var callerWhere = filterExpression;
        if (filterExpression != null && temporalExpression != null)
        {
            filterExpression = new BinaryExpression(filterExpression, BinaryOperator.And, temporalExpression);
        }
        else
        {
            filterExpression ??= temporalExpression;
        }

        var useObjectIdsFastPath = ShouldUseInternalObjectIdsFastPath(resource);
        if (!useObjectIdsFastPath &&
            validatedParams.ObjectIds is { Length: > 0 } objectIds &&
            TryCreateObjectIdsExpression(resource, objectIds, out var objectIdsExpression))
        {
            filterExpression = filterExpression is null
                ? objectIdsExpression
                : new BinaryExpression(filterExpression, BinaryOperator.And, objectIdsExpression);
        }

        if (RefuseHiddenWhereField(context, resource, callerWhere) is { } hiddenFieldRefusal)
        {
            return (null, null, hiddenFieldRefusal);
        }

        SqlFragment? sqlFilter = null;
        if (filterExpression != null)
        {
            var translationResult = _filterExpressionService.Translate(filterExpression, resource);
            if (!translationResult.IsSuccess)
            {
                return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                    ErrorMessages.Validation.InvalidParameter,
                    [translationResult.ErrorMessage ?? "Invalid filter syntax."]));
            }

            sqlFilter = translationResult.SqlFilter;
        }

        var queryAdapterResult = await _queryParameterAdapter.ConvertAsync(
            new GeoServicesQueryRequest
            {
                Parameters = validatedParams,
                ParsedGeometry = parsedGeometry,
                InputSrid = inputSrid,
                OutputSrid = outputSrid,
                QueryLimits = queryLimits,
                SqlFilter = sqlFilter,
                UseObjectIdsFastPath = useObjectIdsFastPath
            },
            resource,
            cancellationToken).ConfigureAwait(false);
        if (!queryAdapterResult.IsSuccess || queryAdapterResult.Query == null)
        {
            return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [queryAdapterResult.ErrorMessage ?? "Invalid query parameters."]));
        }

        var unifiedQuery = _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, resource);
        var unifiedQueryValidation = _queryProcessor.ValidateQuery(unifiedQuery, resource);
        if (!unifiedQueryValidation.IsValid)
        {
            return (null, null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [unifiedQueryValidation.ErrorMessage ?? "Invalid query parameters."]));
        }

        var query = _queryProcessor.ToFeatureQuery(unifiedQuery, resource) with
        {
            Where = validatedParams.Where,
            PublicIdAttributeName = GeoServicesObjectIdFieldResolver.ResolveObjectIdField(resource)?.Name,
            // returnZ/returnM ask the storage read to carry the higher ordinates through the canonical
            // WKB (EWKB) so the converter can emit them; without this the 2D OGC WKB read path strips
            // Z/M before the converter's includeZ/includeM filter ever sees them.
            IncludeZ = validatedParams.ReturnZ,
            IncludeM = validatedParams.ReturnM
        };

        // Resolve gdbVersion to a branch VersionContext (ADR-0051). Absent / SDE.DEFAULT
        // resolves to DEFAULT, where the canonical read overlay is a no-op so the query SQL stays
        // byte-identical (CITE-protected). A named version is Pro-gated and Postgres-only.
        var (versionContext, versionError) = await FeatureServerVersioning.ResolveQueryVersionAsync(
            context, validatedParams.GdbVersion, cancellationToken).ConfigureAwait(false);
        if (versionError != null)
        {
            return (null, null, versionError);
        }

        if (versionContext is { IsDefault: false })
        {
            query = query with { VersionContext = versionContext };
        }

        // Resolve the datum transformation that drives the layerSR -> outSR reprojection.
        // Honors a client-supplied datumTransformation, otherwise applies the Esri default
        // for the pair; an unknown/unsupported request fails explicitly (never silent).
        // An explicit WKID names a geographic pair. Projected endpoints resolve to that
        // geodetic base before catalog lookup so the pipeline is applied, not rejected.
        var layerSrid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var effectiveOutputSrid = query.OutputSrid ?? outputSrid;
        var geodeticLayerSrid = layerSrid;
        int? geodeticOutputSrid = effectiveOutputSrid;
        if (UsesGeodeticDatumPair(validatedParams.DatumTransformation))
        {
            geodeticLayerSrid = await _queryServices
                .ResolveGeodeticBaseSridAsync(layerSrid, cancellationToken)
                .ConfigureAwait(false);
            if (effectiveOutputSrid is int requestedOutputSrid)
            {
                geodeticOutputSrid = await _queryServices
                    .ResolveGeodeticBaseSridAsync(requestedOutputSrid, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var (datumFromSrid, datumToSrid) = SelectDatumResolutionSrids(
            layerSrid,
            effectiveOutputSrid,
            geodeticLayerSrid,
            geodeticOutputSrid,
            validatedParams.DatumTransformation);
        var (datumSelection, datumError) = ResolveDatumTransformation(context,
            new GeoServicesDatumTransformationResolver.ResolutionRequest
            {
                Value = validatedParams.DatumTransformation,
                FromSrid = datumFromSrid,
                ToSrid = datumToSrid ?? datumFromSrid,
                Envelope = TryGeographicQueryEnvelope(query, layerSrid),
                CoordinateEpoch = validatedParams.CoordinateEpoch
            });
        if (datumError is not null)
        {
            return (null, null, datumError);
        }

        if (datumSelection is not null)
        {
            query = query with { OutputDatumTransformation = datumSelection };
        }

        // The client's datumTransformation names the layer-to-output pipeline. The filter
        // has its own pair (filter SRID to layer SRID) and uses the catalog default, not
        // that client WKID. No catalog entry leaves the selection unset so the predicate
        // keeps two-argument ST_Transform.
        if (query.SpatialFilter is { Srid: int filterSrid }
            && filterSrid > 0
            && filterSrid != layerSrid)
        {
            var (filterSelection, filterError) = ResolveDatumTransformation(context,
                new GeoServicesDatumTransformationResolver.ResolutionRequest
                {
                    FromSrid = filterSrid,
                    ToSrid = layerSrid,
                    CoordinateEpoch = validatedParams.CoordinateEpoch
                });
            if (filterError is not null)
            {
                return (null, null, filterError);
            }

            if (filterSelection is not null)
            {
                query = query with { SpatialFilterDatumTransformation = filterSelection };
            }
        }

        return (query, outputSrid, null);
    }

    private (DatumTransformationSelection? Selection, IResult? Error) ResolveDatumTransformation(
        HttpContext context, GeoServicesDatumTransformationResolver.ResolutionRequest request)
    {
        var result = GeoServicesDatumTransformationResolver.Resolve(_datumTransformationCatalog, request);
        if (result.Error is { } error)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "Invalid datumTransformation", [error]));
        }

        if (!string.IsNullOrWhiteSpace(request.Value))
        {
            FeatureServerLog.DatumTransformationRequested(_logger, request.Value);
        }

        return (result.Selection, null);
    }

    // An explicit datum transformation is catalogued on the geographic pair, so projected SRIDs use their geodetic bases, while an omitted transformation keeps the raw SRIDs for PROJ's SRID-only pipeline.
    internal static (int FromSrid, int? ToSrid) SelectDatumResolutionSrids(
        int layerSrid,
        int? outputSrid,
        int geodeticLayerSrid,
        int? geodeticOutputSrid,
        string? datumTransformationValue)
    {
        if (!UsesGeodeticDatumPair(datumTransformationValue))
        {
            return (layerSrid, outputSrid);
        }

        return (geodeticLayerSrid, geodeticOutputSrid ?? outputSrid);
    }

    private static bool UsesGeodeticDatumPair(string? datumTransformationValue)
        => !string.IsNullOrWhiteSpace(datumTransformationValue);

    private static DatumAreaEnvelope? TryGeographicQueryEnvelope(FeatureQuery query, int layerSrid)
    {
        if (!GeographicSridClassifier.IsGeographicSrid(layerSrid)
            || query.SpatialFilter is not { IsSimpleEnvelope: true } filter
            || filter.EnvelopeMinX is not double west
            || filter.EnvelopeMinY is not double south
            || filter.EnvelopeMaxX is not double east
            || filter.EnvelopeMaxY is not double north)
        {
            return null;
        }

        if (filter.Srid is int filterSrid
            && filterSrid != layerSrid
            && !GeographicSridClassifier.IsGeographicSrid(filterSrid))
        {
            return null;
        }

        return new DatumAreaEnvelope(west, south, east, north);
    }

    // Hidden fields are left out of every public read path, so the caller's where may not name one.
    // Only the caller's expression is checked (server-built time and object-ID predicates are exempt),
    // and the refusal comes from translating it without the hidden fields, so a hidden field gets
    // exactly the answer an undeclared one gets.
    private IResult? RefuseHiddenWhereField(HttpContext context, MetadataV2Object resource, FilterExpression? callerWhere)
    {
        var hidden = resource.HiddenSchemaFieldNames();
        if (callerWhere is null || hidden.Count == 0 ||
            !FeatureQuerySecurity.CollectFieldReferences(callerWhere).Any(hidden.Contains))
        {
            return null;
        }

        var refusal = _filterExpressionService.Translate(callerWhere, resource.WithoutHiddenSchemaFields());
        return StandardErrorHelpers.CreateBadRequest(context,
            ErrorMessages.Validation.InvalidParameter,
            [refusal.ErrorMessage ?? "Invalid filter syntax."]);
    }

    // A declared objectid may be a source attribute with a separate storage key.
    private static bool ShouldUseInternalObjectIdsFastPath(MetadataV2Object resource)
        => GeoServicesObjectIdFieldResolver.ResolveObjectIdField(resource) is null;

    private static bool TryCreateObjectIdsExpression(
        MetadataV2Object resource,
        IReadOnlyCollection<long> objectIds,
        out FilterExpression expression)
    {
        expression = null!;
        var objectIdField = GeoServicesObjectIdFieldResolver.ResolveObjectIdField(resource);
        if (objectIdField is null)
        {
            return false;
        }

        expression = new BinaryExpression(
            new PropertyReference(objectIdField.Name),
            BinaryOperator.In,
            new ValueList(objectIds
                .Distinct()
                .Select(static objectId => new Literal(objectId, LiteralType.Number))
                .ToArray()));
        return true;
    }

    private static bool IsNoOpFilterExpression(FilterExpression expression)
        => expression switch
        {
            Literal { Type: LiteralType.Boolean, Value: true } => true,
            BinaryExpression
            {
                Operator: BinaryOperator.Equal,
                Left: Literal left,
                Right: Literal right
            } => AreEquivalentLiteralValues(left, right),
            BinaryExpression
            {
                Operator: BinaryOperator.And,
                Left: var left,
                Right: var right
            } => IsNoOpFilterExpression(left) && IsNoOpFilterExpression(right),
            _ => false
        };

    private static bool AreEquivalentLiteralValues(Literal left, Literal right)
    {
        if (left.Type != right.Type)
        {
            return false;
        }

        return left.Type == LiteralType.Number
            ? string.Equals(
                Convert.ToString(left.Value, CultureInfo.InvariantCulture),
                Convert.ToString(right.Value, CultureInfo.InvariantCulture),
                StringComparison.Ordinal)
            : Equals(left.Value, right.Value);
    }

    private async Task<int?> ResolveRequestedWebMercatorAliasAsync(
        QueryParameters validatedParams,
        int? outputSrid,
        CancellationToken cancellationToken)
    {
        if (!validatedParams.OutSrSpecified || !outputSrid.HasValue)
        {
            return null;
        }

        var rawOutSrid = await _queryServices.ParseSridAsync(validatedParams.OutSr, cancellationToken).ConfigureAwait(false);
        return rawOutSrid.HasValue
            && rawOutSrid.Value != outputSrid.Value
            && SpatialReferenceExtensions.NormalizeWebMercatorSrid(rawOutSrid.Value) == outputSrid.Value
            ? rawOutSrid.Value
            : null;
    }

    // Grouped statistics default to the full transfer limit rather than the feature page default,
    // because clients read an unpaged statistics response as the complete set of groups.
    internal static int StatisticsPageSize(int? requestedRecordCount, QueryLimits queryLimits) =>
        requestedRecordCount is > 0 and < int.MaxValue
            ? Math.Min(requestedRecordCount.Value, queryLimits.MaxRecordCount)
            : queryLimits.MaxRecordCount;

    private async Task<QueryResponse> ExecuteJsonQueryResponseAsync(
        string serviceId,
        int layerId,
        QueryLayerContext queryLayer,
        QueryParameters validatedParams,
        int? requestedRecordCount,
        FeatureQuery query,
        int? outputSrid,
        QueryLimits queryLimits,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(validatedParams.OutStatistics))
        {
            if (!TryParseStatisticsDefinitions(validatedParams.OutStatistics, queryLayer.Resource, out var statisticsDefs, out var statsError))
            {
                throw new ArgumentException(statsError ?? InvalidOutStatisticsJsonMessage);
            }

            ImmutableArray<string>? groupByFields = null;
            if (!string.IsNullOrWhiteSpace(validatedParams.GroupByFieldsForStatistics))
            {
                if (!TryParseGroupByFields(validatedParams.GroupByFieldsForStatistics, queryLayer.Resource, out var parsedGroupBy, out var groupByError))
                {
                    throw new ArgumentException(groupByError ?? "groupByFieldsForStatistics must contain valid field names.");
                }

                groupByFields = parsedGroupBy;
            }

            var statisticsAccessError = await ValidateStatisticsFieldAccessAsync(
                context, queryLayer.Resource, statisticsDefs, groupByFields, cancellationToken).ConfigureAwait(false);
            if (statisticsAccessError != null)
            {
                throw new ArgumentException(statisticsAccessError);
            }

            ImmutableArray<HavingCondition>? havingConditions = null;
            if (!string.IsNullOrWhiteSpace(validatedParams.Having))
            {
                if (!TryParseHavingConditions(validatedParams.Having, statisticsDefs, queryLayer.Resource, out var parsedHaving, out var havingError))
                {
                    throw new ArgumentException(havingError ?? "having clause could not be parsed.");
                }

                havingConditions = parsedHaving;
            }

            // orderByFields on an aggregate query names statistic aliases /
            // group-by fields, not layer fields, so it is resolved against the parsed
            // declarations here (see GeoServicesStatisticsOrderBy).
            if (!GeoServicesStatisticsOrderBy.TryResolve(
                    validatedParams.OrderByFields,
                    statisticsDefs,
                    groupByFields,
                    out var statisticsOrderBy,
                    out var statisticsOrderByError))
            {
                throw new ArgumentException(statisticsOrderByError ?? "orderByFields could not be parsed.");
            }

            var statisticsLimit = StatisticsPageSize(requestedRecordCount, queryLimits);
            var statisticsQuery = query with
            {
                OutStatistics = statisticsDefs,
                GroupByFields = groupByFields,
                Having = havingConditions,
                Limit = checked(statisticsLimit + 1),
                Offset = query.Offset,
                OrderBy = statisticsOrderBy.IsDefaultOrEmpty ? null : statisticsOrderBy,
                Distinct = false
            };

            var stopwatch = Stopwatch.StartNew();
            var statisticsRows = await _queryExecutor.QueryStatisticsAsync(
                queryLayer.Service,
                queryLayer.Resource,
                queryLayer.Publication,
                queryLayer.StorageLayerId,
                statisticsQuery,
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            FeatureServerLog.QueryExecuted(_logger, "statistics", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);

            var statisticsExceeded = statisticsRows.Length > statisticsLimit;
            var boundedStatisticsRows = statisticsExceeded
                ? statisticsRows[..statisticsLimit]
                : statisticsRows;
            return BuildStatisticsResponse(
                queryLayer.Resource, statisticsDefs, groupByFields, boundedStatisticsRows, statisticsExceeded);
        }

        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(queryLayer.Resource);

        if (validatedParams.ReturnCountOnly && !validatedParams.ReturnExtentOnly)
        {
            var stopwatch = Stopwatch.StartNew();
            var (count, countError) = await ResolveReturnCountAsync(
                queryLayer.Service,
                queryLayer.Resource,
                queryLayer.Publication,
                queryLayer.StorageLayerId,
                query,
                validatedParams,
                queryLimits.MaxRecordCount,
                cancellationToken).ConfigureAwait(false);
            if (countError is not null)
            {
                throw new ArgumentException(countError);
            }

            stopwatch.Stop();
            FeatureServerLog.QueryExecuted(_logger, "count", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);
            return new QueryResponse
            {
                Count = count,
                Features = null
            };
        }

        if (validatedParams.ReturnExtentOnly)
        {
            var stopwatch = Stopwatch.StartNew();

            // GetExtentAsync and CountAsync are independent reads over the same query
            // (neither depends on the other's result), so run them concurrently instead
            // of as two sequential round trips.
            var extentTask = _queryExecutor.GetExtentAsync(
                queryLayer.Service,
                queryLayer.Resource,
                queryLayer.Publication,
                queryLayer.StorageLayerId,
                query,
                cancellationToken);
            var extentCountTask = _queryExecutor.CountAsync(
                queryLayer.Service,
                queryLayer.Resource,
                queryLayer.Publication,
                queryLayer.StorageLayerId,
                query,
                cancellationToken);
            await Task.WhenAll(extentTask, extentCountTask).ConfigureAwait(false);
            var extent = await extentTask.ConfigureAwait(false);
            var extentCount = await extentCountTask.ConfigureAwait(false);
            stopwatch.Stop();
            FeatureServerLog.QueryExecuted(_logger, "extent", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);
            extent ??= await ResolveExtentFallbackAsync(context, validatedParams, queryLayer.Resource, outputSrid, cancellationToken).ConfigureAwait(false);
            return new QueryResponse
            {
                Extent = extent.HasValue ? extent.Value.ToExtentInfo() : null,
                Count = extentCount,
                Features = null
            };
        }

        if (validatedParams.ReturnIdsOnly)
        {
            var stopwatch = Stopwatch.StartNew();
            QueryResult<Feature> result = await _queryExecutor.QueryWithValidationAsync(
                queryLayer.Service,
                queryLayer.Resource,
                queryLayer.Publication,
                queryLayer.StorageLayerId,
                query,
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            FeatureServerLog.QueryExecuted(_logger, "ids", serviceId, layerId, stopwatch.Elapsed.TotalMilliseconds);

            return new QueryResponse
            {
                ObjectIdFieldName = objectIdFieldName,
                ObjectIds = result.Items
                        .Select(feature => GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(feature, objectIdFieldName))
                        .ToArray(),
                ExceededTransferLimit = result.HasMoreResults,
                Features = null
            };
        }

        string[]? outFields;
        if (string.IsNullOrEmpty(validatedParams.OutFields))
        {
            outFields = null;
        }
        else
        {
            var parsed = validatedParams.OutFields
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(f => f.Trim())
                .Where(f => f.Length > 0)
                .ToArray();
            outFields = parsed.Length == 0 ? null : parsed;
        }

        var shouldApplyDistinct = validatedParams.ReturnDistinctValues && outFields is { Length: > 0 };
        var distinctObjectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(queryLayer.Resource);
        var suppressDistinctObjectId = shouldApplyDistinct &&
            !outFields!.Any(field => field.Equals(distinctObjectIdFieldName, StringComparison.OrdinalIgnoreCase));
        // Providers that advertise distinct-before-pagination receive a one-row probe
        // after the requested page. Other providers use a complete materialized fallback
        // so OFFSET is never applied before de-duplication.
        var providerAppliesDistinct = shouldApplyDistinct && await _queryExecutor.SupportsDistinctValuesAsync(
            queryLayer.Service,
            queryLayer.Resource,
            queryLayer.Publication,
            queryLayer.StorageLayerId,
            cancellationToken).ConfigureAwait(false);
        var distinctScanLimit = checked((query.Limit ?? queryLimits.MaxRecordCount) + 1);
        var distinctFallbackCap = DistinctFallbackScanCap(queryLimits.MaxRecordCount);
        var queryForExecution = BuildDistinctExecutionQuery(
            query,
            shouldApplyDistinct,
            providerAppliesDistinct,
            distinctScanLimit,
            distinctFallbackCap);
        var queryStopwatch = Stopwatch.StartNew();
        QueryResult<Feature> queryResult = await _queryExecutor.QueryWithValidationAsync(
            queryLayer.Service,
            queryLayer.Resource,
            queryLayer.Publication,
            queryLayer.StorageLayerId,
            queryForExecution,
            cancellationToken).ConfigureAwait(false);
        queryStopwatch.Stop();
        FeatureServerLog.QueryExecuted(_logger, "query", serviceId, layerId, queryStopwatch.Elapsed.TotalMilliseconds);

        if (shouldApplyDistinct)
        {
            if (!providerAppliesDistinct && queryResult.Items.Length > distinctFallbackCap)
            {
                throw new ArgumentException(DistinctScanExceededMessage);
            }

            var distinctScanTruncated = providerAppliesDistinct && queryResult.Items.Length >= distinctScanLimit;
            queryResult = ApplyDistinctValues(queryResult, outFields!);
            queryResult = ApplyPaginationWindow(
                queryResult,
                offset: providerAppliesDistinct ? null : query.Offset,
                limit: query.Limit,
                scanTruncated: distinctScanTruncated);
        }

        var requestedOutputSrid = await ResolveRequestedWebMercatorAliasAsync(validatedParams, outputSrid, cancellationToken).ConfigureAwait(false);

        (object? formattedResponse, _) = await _queryServices.FormatQueryResultAsync(
            queryResult,
            queryLayer.Resource,
            "json",
            validatedParams.ReturnGeometry,
            outputSrid,
            validatedParams.ReturnZ,
            validatedParams.ReturnM,
            validatedParams.GeometryPrecision,
            validatedParams.MaxAllowableOffset,
            outFields,
            suppressObjectId: suppressDistinctObjectId,
            returnCentroid: validatedParams.ReturnCentroid,
            requestedOutputSrid: requestedOutputSrid).ConfigureAwait(false);

        var response = (QueryResponse)formattedResponse!;
        FeatureServerLog.QueryCompleted(_logger, serviceId, layerId, queryResult.Items.Length, queryResult.TotalCount);
        return response;
    }

    private static int CountResponseItems(QueryResponse response)
        => response.Features?.Length
           ?? response.ObjectIds?.Length
           ?? (int)Math.Min(response.Count ?? 0, int.MaxValue);

    private sealed class StreamingResult : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => Task.CompletedTask;
    }

    internal static async ValueTask<FeatureExtent?> ResolveExtentFallbackAsync(
        HttpContext context,
        QueryParameters queryParams,
        MetadataV2Object resource,
        int? outputSrid,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(queryParams);
        ArgumentNullException.ThrowIfNull(resource);

        var bbox = resource.ReadBbox();
        if (!CanFallbackToLayerExtent(queryParams) || bbox is null)
        {
            return null;
        }

        var layerExtent = FeatureExtent.Create(
            bbox.West,
            bbox.South,
            bbox.East,
            bbox.North,
            resource.ReadSrid() ?? SpatialReference.WGS84.Wkid);
        if (!outputSrid.HasValue || outputSrid.Value == layerExtent.SpatialReference)
        {
            return layerExtent;
        }

        var transformService = context.RequestServices.GetService<ICoordinateTransformService>();
        if (transformService is null)
        {
            return null;
        }

        var transformedExtent = await transformService.TransformExtentAsync(
            layerExtent.MinX,
            layerExtent.MinY,
            layerExtent.MaxX,
            layerExtent.MaxY,
            layerExtent.SpatialReference,
            outputSrid.Value,
            cancellationToken);

        return transformedExtent.HasValue
            ? FeatureExtent.Create(
                transformedExtent.Value.MinX,
                transformedExtent.Value.MinY,
                transformedExtent.Value.MaxX,
                transformedExtent.Value.MaxY,
                outputSrid.Value)
            : null;
    }

    internal static bool CanFallbackToLayerExtent(QueryParameters queryParams)
    {
        ArgumentNullException.ThrowIfNull(queryParams);

        if (queryParams.ObjectIds is { Length: > 0 } ||
            !string.IsNullOrWhiteSpace(queryParams.Geometry) ||
            !string.IsNullOrWhiteSpace(queryParams.Time))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(queryParams.Where))
        {
            return true;
        }

        var normalizedWhere = string.Concat(queryParams.Where.Where(ch => !char.IsWhiteSpace(ch)));
        return string.Equals(normalizedWhere, "1=1", StringComparison.Ordinal);
    }

    private static ValidationResult ValidateBboxAreaLimit(
        GeoServicesGeometry geometry,
        SpatialReference spatialReference,
        double maxBboxAreaSqKm)
    {
        if (maxBboxAreaSqKm <= 0)
        {
            return ValidationResult.Success();
        }

        if (!TryGetGeometryEnvelope(geometry, out var minX, out var minY, out var maxX, out var maxY))
        {
            return ValidationResult.Success();
        }

        // Dateline-crossing envelopes intentionally bypass the bbox-area limit.
        // Their wrapped width is protocol-valid, but a naive area clamp would
        // reject legitimate Pacific queries and browser `.within(bounds)` calls.
        if (spatialReference.IsGeographic && minX > maxX)
        {
            return ValidationResult.Success();
        }

        if (!TryCalculateBoundingBoxAreaSqKm(minX, minY, maxX, maxY, spatialReference, out var bboxAreaSqKm, out var areaError))
        {
            return ValidationResult.Failure(areaError!);
        }

        if (bboxAreaSqKm <= maxBboxAreaSqKm)
        {
            return ValidationResult.Success();
        }

        return ValidationResult.Failure(
            $"Geometry bounding box area ({bboxAreaSqKm.ToString("F2", CultureInfo.InvariantCulture)} sq km) exceeds maximum allowed area ({maxBboxAreaSqKm.ToString("F2", CultureInfo.InvariantCulture)} sq km).");
    }

    private static ValidationResult ValidateGeometryCoordinates(
        GeoServicesGeometry geometry,
        SpatialReference spatialReference)
    {
        var isGeographic = spatialReference.IsGeographic;

        if (!TryValidateCoordinatePair(geometry.X, geometry.Y, isGeographic, out var errorMessage))
        {
            return ValidationResult.Failure(errorMessage!);
        }

        var hasEnvelopeCoordinates = geometry.Xmin.HasValue || geometry.Ymin.HasValue || geometry.Xmax.HasValue || geometry.Ymax.HasValue;
        if (hasEnvelopeCoordinates)
        {
            if (!geometry.Xmin.HasValue || !geometry.Ymin.HasValue || !geometry.Xmax.HasValue || !geometry.Ymax.HasValue)
            {
                return ValidationResult.Failure("Envelope geometry must include xmin, ymin, xmax, and ymax values.");
            }

            if (isGeographic)
            {
                if (!GeographicEnvelope.TryNormalize(
                        geometry.Xmin.Value,
                        geometry.Ymin.Value,
                        geometry.Xmax.Value,
                        geometry.Ymax.Value,
                        out _,
                        out errorMessage))
                {
                    return ValidationResult.Failure(errorMessage!);
                }
            }
            else
            {
                if (!TryValidateCoordinatePair(geometry.Xmin, geometry.Ymin, isGeographic: false, out errorMessage) ||
                    !TryValidateCoordinatePair(geometry.Xmax, geometry.Ymax, isGeographic: false, out errorMessage))
                {
                    return ValidationResult.Failure(errorMessage!);
                }

                if (geometry.Ymin.Value > geometry.Ymax.Value)
                {
                    return ValidationResult.Failure("Envelope latitude range is invalid.");
                }

                if (geometry.Xmin.Value > geometry.Xmax.Value)
                {
                    return ValidationResult.Failure("Envelope x range is invalid.");
                }
            }
        }

        if (!TryValidateCoordinateCollection(geometry.Points, isGeographic, out errorMessage) ||
            !TryValidateCoordinatePathCollection(geometry.Paths, isGeographic, out errorMessage) ||
            !TryValidateCoordinatePathCollection(geometry.Rings, isGeographic, out errorMessage))
        {
            return ValidationResult.Failure(errorMessage!);
        }

        return ValidationResult.Success();
    }

    private static bool TryGetGeometryEnvelope(
        GeoServicesGeometry geometry,
        out double minX,
        out double minY,
        out double maxX,
        out double maxY)
    {
        minX = 0;
        minY = 0;
        maxX = 0;
        maxY = 0;
        var hasCoordinates = false;

        if (geometry.Xmin.HasValue && geometry.Ymin.HasValue && geometry.Xmax.HasValue && geometry.Ymax.HasValue)
        {
            minX = geometry.Xmin.Value;
            minY = geometry.Ymin.Value;
            maxX = geometry.Xmax.Value;
            maxY = geometry.Ymax.Value;
            hasCoordinates = true;
        }

        hasCoordinates = ExtendEnvelope(geometry.X, geometry.Y, ref minX, ref minY, ref maxX, ref maxY, hasCoordinates) || hasCoordinates;

        if (geometry.Points != null)
        {
            foreach (var point in geometry.Points)
            {
                if (point is not { Length: >= 2 })
                {
                    continue;
                }

                hasCoordinates = ExtendEnvelope(point[0], point[1], ref minX, ref minY, ref maxX, ref maxY, hasCoordinates) || hasCoordinates;
            }
        }

        if (geometry.Paths != null)
        {
            foreach (var path in geometry.Paths)
            {
                if (path == null)
                {
                    continue;
                }

                foreach (var coordinate in path)
                {
                    if (coordinate is not { Length: >= 2 })
                    {
                        continue;
                    }

                    hasCoordinates = ExtendEnvelope(coordinate[0], coordinate[1], ref minX, ref minY, ref maxX, ref maxY, hasCoordinates) || hasCoordinates;
                }
            }
        }

        if (geometry.Rings != null)
        {
            foreach (var ring in geometry.Rings)
            {
                if (ring == null)
                {
                    continue;
                }

                foreach (var coordinate in ring)
                {
                    if (coordinate is not { Length: >= 2 })
                    {
                        continue;
                    }

                    hasCoordinates = ExtendEnvelope(coordinate[0], coordinate[1], ref minX, ref minY, ref maxX, ref maxY, hasCoordinates) || hasCoordinates;
                }
            }
        }

        return hasCoordinates;
    }

    private static bool ExtendEnvelope(
        double? x,
        double? y,
        ref double minX,
        ref double minY,
        ref double maxX,
        ref double maxY,
        bool hasCoordinates)
    {
        if (!x.HasValue || !y.HasValue || !double.IsFinite(x.Value) || !double.IsFinite(y.Value))
        {
            return false;
        }

        if (!hasCoordinates)
        {
            minX = x.Value;
            maxX = x.Value;
            minY = y.Value;
            maxY = y.Value;
            return true;
        }

        minX = Math.Min(minX, x.Value);
        minY = Math.Min(minY, y.Value);
        maxX = Math.Max(maxX, x.Value);
        maxY = Math.Max(maxY, y.Value);
        return true;
    }

    private static bool TryValidateCoordinateCollection(
        double[][]? coordinates,
        bool isGeographic,
        out string? errorMessage)
    {
        errorMessage = null;

        if (coordinates == null)
        {
            return true;
        }

        foreach (var coordinate in coordinates)
        {
            if (coordinate is not { Length: >= 2 })
            {
                errorMessage = "Geometry coordinate pairs must include both x and y values.";
                return false;
            }

            if (!TryValidateCoordinatePair(coordinate[0], coordinate[1], isGeographic, out errorMessage))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateCoordinatePathCollection(
        double[][][]? paths,
        bool isGeographic,
        out string? errorMessage)
    {
        errorMessage = null;

        if (paths == null)
        {
            return true;
        }

        var pathIndex = 0;
        while (pathIndex < paths.Length)
        {
            if (!TryValidateCoordinateCollection(paths[pathIndex], isGeographic, out errorMessage))
            {
                return false;
            }

            pathIndex++;
        }

        return true;
    }

    private static bool TryValidateCoordinatePair(
        double? x,
        double? y,
        bool isGeographic,
        out string? errorMessage)
    {
        errorMessage = null;

        if (!x.HasValue && !y.HasValue)
        {
            return true;
        }

        if (!x.HasValue || !y.HasValue)
        {
            errorMessage = "Geometry coordinate pairs must include both x and y values.";
            return false;
        }

        if (!double.IsFinite(x.Value) || !double.IsFinite(y.Value))
        {
            errorMessage = "Geometry contains non-finite coordinate values.";
            return false;
        }

        if (!isGeographic)
        {
            return true;
        }

        if (x.Value < -180.0 || x.Value > 180.0)
        {
            errorMessage = "Geographic longitude values must be between -180 and 180 degrees.";
            return false;
        }

        if (y.Value < -90.0 || y.Value > 90.0)
        {
            errorMessage = "Geographic latitude values must be between -90 and 90 degrees.";
            return false;
        }

        return true;
    }

    private static string CreateSpatialReferenceErrorMessage(string parameterName, string? rawValue)
        => string.IsNullOrWhiteSpace(rawValue)
            ? $"{parameterName} must not be empty."
            : $"Unsupported {parameterName} value: {rawValue}";

    internal enum MissingInputSridDecision
    {
        UseResolved,

        RejectInSr,

        RejectGeometrySpatialReference,

        FallBackToLayer,
    }

    internal static MissingInputSridDecision DecideMissingInputSrid(
        bool inSrSpecified,
        int? resolvedSrid,
        GeoServicesSpatialReference? geometrySpatialReference)
    {
        if (resolvedSrid.HasValue)
        {
            return MissingInputSridDecision.UseResolved;
        }

        if (inSrSpecified)
        {
            return MissingInputSridDecision.RejectInSr;
        }

        if (GeometryCarriesSpatialReference(geometrySpatialReference))
        {
            return MissingInputSridDecision.RejectGeometrySpatialReference;
        }

        return MissingInputSridDecision.FallBackToLayer;
    }

    internal static bool GeometryCarriesSpatialReference(GeoServicesSpatialReference? spatialReference)
        => spatialReference is { Wkid: > 0 }
            || spatialReference?.LatestWkid is > 0
            || !string.IsNullOrWhiteSpace(spatialReference?.Wkt);

    internal static string DescribeUnresolvableGeometrySpatialReference(GeoServicesSpatialReference? spatialReference)
    {
        if (!string.IsNullOrWhiteSpace(spatialReference?.Wkt))
        {
            return spatialReference.Wkt;
        }

        if (spatialReference?.Wkid is > 0)
        {
            return spatialReference.Wkid.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (spatialReference?.LatestWkid is > 0)
        {
            return spatialReference.LatestWkid.Value.ToString(CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }

    private static SpatialReference ResolveAreaLimitSpatialReference(
        MetadataV2Object resource,
        GeoServicesGeometry geometry,
        int srid)
    {
        var geometrySpatialReference = geometry.SpatialReference;
        if (!string.IsNullOrWhiteSpace(geometrySpatialReference?.Wkt))
        {
            return SpatialReference.Create(
                srid,
                geometrySpatialReference.LatestWkid,
                geometrySpatialReference.VcsWkid,
                geometrySpatialReference.LatestVcsWkid,
                geometrySpatialReference.Wkt);
        }

        if (resource.ReadSrid() == srid)
        {
            return SpatialReference.Create(srid);
        }

        return srid switch
        {
            4326 => SpatialReference.WGS84,
            3857 => SpatialReference.WebMercator,
            _ => SpatialReference.Create(srid)
        };
    }

    private static bool TryCalculateBoundingBoxAreaSqKm(
        double minX,
        double minY,
        double maxX,
        double maxY,
        SpatialReference spatialReference,
        out double areaSqKm,
        out string? errorMessage)
    {
        areaSqKm = 0;
        errorMessage = null;

        if (spatialReference.IsGeographic)
        {
            areaSqKm = CalculateGeographicAreaSqKm(minX, minY, maxX, maxY);
            return true;
        }

        if (!TryResolveProjectedMetersPerUnit(spatialReference, out var metersPerUnit))
        {
            errorMessage =
                $"Geometry bounding box area limit cannot be evaluated for projected SRID {spatialReference.Wkid} because its linear units are unknown. Specify geometry in a geographic CRS or provide WKT for the projected CRS.";
            return false;
        }

        var width = Math.Abs(maxX - minX);
        var height = Math.Abs(maxY - minY);
        areaSqKm = width * height * metersPerUnit * metersPerUnit / 1_000_000.0;
        return true;
    }

    private static double CalculateGeographicAreaSqKm(double minLon, double minLat, double maxLon, double maxLat)
    {
        const double earthRadiusKm = 6371.0088;

        var normalizedMinLat = Math.Clamp(minLat, -90.0, 90.0);
        var normalizedMaxLat = Math.Clamp(maxLat, -90.0, 90.0);
        var minLatRad = DegreesToRadians(Math.Min(normalizedMinLat, normalizedMaxLat));
        var maxLatRad = DegreesToRadians(Math.Max(normalizedMinLat, normalizedMaxLat));

        var longitudeSpan = maxLon >= minLon
            ? maxLon - minLon
            : (360.0 - minLon) + maxLon;
        longitudeSpan = Math.Clamp(Math.Abs(longitudeSpan), 0.0, 360.0);
        var longitudeSpanRad = DegreesToRadians(longitudeSpan);

        var sphericalBand = Math.Abs(Math.Sin(maxLatRad) - Math.Sin(minLatRad));
        return earthRadiusKm * earthRadiusKm * sphericalBand * longitudeSpanRad;
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;

    private static bool TryResolveProjectedMetersPerUnit(SpatialReference spatialReference, out double metersPerUnit)
    {
        metersPerUnit = 0;

        if (spatialReference.IsGeographic)
        {
            return false;
        }

        if (spatialReference.Wkid == SpatialReference.WebMercator.Wkid)
        {
            metersPerUnit = 1.0;
            return true;
        }

        if (CrsLinearUnitFactor.LinearUnitFromWkt(spatialReference.Wkt) is not { } fromWkt)
        {
            return false;
        }

        metersPerUnit = fromWkt;
        return true;
    }

    // Parameters that change *result semantics* — rejecting them is correct because
    // silently ignoring would return output that differs from what the client asked for.
    //
    // Compatibility parameters that ArcGIS clients routinely send by default
    // (gdbVersion, quantizationParameters, datumTransformation, unknown resultType)
    // are silently accepted to preserve interop; a fail-closed response here would
    // break out-of-the-box connections from ArcGIS Pro and the JS API.
    private static bool TryValidateUnsupportedParameters(QueryParameters queryParams, out string? errorMessage)
    {
        var unsupported = new List<string>();

        // returnExceededLimitFeatures is accepted and ignored: Honua already reports
        // exceededTransferLimit when more rows exist within the page, so the flag needs no
        // special handling. The ArcGIS Maps SDK for .NET ServiceFeatureTable.QueryFeaturesAsync
        // always sends it, so rejecting it broke every .NET FeatureServer client.
        //
        // returnTrueCurves is accepted as a no-op on OUTPUT. True-curve INPUT (curvePaths/
        // curveRings on applyEdits or query geometry) is densified to linear vertices by
        // CurveGeometryConverter before storage, and NTS/WKB cannot represent a
        // true curve, so stored geometry is always linear and cannot be losslessly re-curved.
        // Honua therefore still advertises supportsTrueCurve=false and emits linearized geometry;
        // ArcGIS clients may still include the flag on otherwise ordinary feature queries.

        if (unsupported.Count == 0)
        {
            errorMessage = null;
            return true;
        }

        errorMessage = $"Unsupported query parameters: {string.Join(", ", unsupported)}.";
        return false;
    }

    // Accepting sqlFormat=native never enables provider-native SQL: standard, native, and none all parse the where clause in the standardized ArcGIS-SQL dialect, and only an unrecognized token is rejected.
    private static bool TryValidateSqlFormat(QueryParameters queryParams, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(queryParams.SqlFormat))
        {
            return true;
        }

        var normalized = queryParams.SqlFormat.Trim();
        if (normalized.Equals("standard", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("native", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        errorMessage = "sqlFormat must be one of: standard, native.";
        return false;
    }

    private static async Task<string?> ValidateStatisticsFieldAccessAsync(
        HttpContext context,
        MetadataV2Object resource,
        ImmutableArray<StatisticDefinition> statistics,
        ImmutableArray<string>? groupByFields,
        CancellationToken cancellationToken)
    {
        // Hidden fields are absent from public query fields. Apply the same boundary
        // to aggregates, and resolve request-scoped masks before emitting alias schema.
        var unavailableFields = resource.SchemaFields.Where(field => field.Hidden)
            .Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var maskSource = context.RequestServices.GetService<IFieldMaskSource>();
        if (maskSource != null)
        {
            unavailableFields.UnionWith(await maskSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false));
        }

        var unavailable = statistics.Select(statistic => statistic.OnStatisticField)
            .Concat(groupByFields ?? ImmutableArray<string>.Empty)
            .FirstOrDefault(unavailableFields.Contains);
        return unavailable == null ? null : $"Field '{unavailable}' is not available for statistics.";
    }

    internal static QueryResponse BuildStatisticsResponse(
        MetadataV2Object resource,
        ImmutableArray<StatisticDefinition> statistics,
        ImmutableArray<string>? groupByFields,
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows,
        bool exceededTransferLimit)
    {
        // Clients construct aggregate output tables from fields, including
        // when every value is null or grouping yields no rows. Source declarations
        // determine the schema; sampling a first feature cannot provide it.
        var sourceFields = resource.SchemaFields.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        var fields = new List<GeoServicesFieldInfo>();
        var fieldIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        foreach (var group in groupByFields ?? ImmutableArray<string>.Empty)
        {
            var source = SourceField(group);
            AddField(QueryFormatter.MapFieldInfo(source, objectIdFieldName) with
            {
                Name = group,
                Editable = false,
                DefaultValue = null
            });
        }

        foreach (var statistic in statistics)
        {
            var source = SourceField(statistic.OnStatisticField);
            var type = statistic.StatisticType switch
            {
                StatisticType.Count => rows.Any(row => row.TryGetValue(statistic.OutStatisticFieldName, out var value)
                    && value != null && Convert.ToDecimal(value, CultureInfo.InvariantCulture) > int.MaxValue)
                    ? MetadataV2FieldType.BigInteger : MetadataV2FieldType.Integer,
                StatisticType.Sum or StatisticType.Avg or StatisticType.Stddev or StatisticType.Var => MetadataV2FieldType.Double,
                _ => source.Type
            };
            // Esri's statistics response uses integer counts, double-valued numeric
            // aggregates and the source type for MIN/MAX. An aggregate over an OID
            // is an ordinary numeric result column, never a synthetic object ID.
            var output = source with
            {
                Name = statistic.OutStatisticFieldName,
                Alias = statistic.OutStatisticFieldName,
                Type = type,
                SqlType = null,
                Nullable = statistic.StatisticType != StatisticType.Count,
                Editable = false,
                DefaultValue = null,
                Domain = null,
                Length = statistic.StatisticType is StatisticType.Min or StatisticType.Max ? source.Length : null
            };
            AddField(QueryFormatter.MapFieldInfo(output, string.Empty));
        }

        var dateFields = fields.Where(field => field.Type == "esriFieldTypeDate")
            .Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var features = rows.Select(row =>
        {
            var attributes = row.Where(pair => fieldIndices.ContainsKey(pair.Key))
                .ToDictionary(pair => pair.Key, pair => GeoServicesAttributeValue(pair.Value), StringComparer.OrdinalIgnoreCase);
            GeoServicesFieldConventions.CoerceDateAttributes(attributes, dateFields);
            return new GeoServicesFeature { Attributes = attributes, IncludeGeometry = false };
        }).ToArray();
        return new QueryResponse { Fields = fields.ToArray(), Features = features, ExceededTransferLimit = exceededTransferLimit };

        MetadataV2Field SourceField(string name) => sourceFields.TryGetValue(name, out var field)
            ? field : new MetadataV2Field { Name = name, Type = MetadataV2FieldType.BigInteger };

        void AddField(GeoServicesFieldInfo field)
        {
            // Provider dictionaries retain the last column when an aggregate alias
            // collides with a group key or previous alias. Describe that same column once.
            if (fieldIndices.TryGetValue(field.Name, out var index))
            {
                fields[index] = field;
            }
            else
            {
                fieldIndices.Add(field.Name, fields.Count);
                fields.Add(field);
            }
        }
    }

    // Statistics rows and ordinary feature rows share one Esri projection. The
    // conversion is applied in this handler rather than in the shared formatter;
    // nothing about it prevents moving it there. Ordinary rows need it for the same
    // reason statistics rows do: see GeoServicesAttributeProjection.
    private static object? GeoServicesAttributeValue(object? value)
        => GeoServicesAttributeProjection.ToEsriValue(value);

    internal static bool TryParseStatisticsDefinitions(
        string outStatisticsJson,
        MetadataV2Object resource,
        out ImmutableArray<StatisticDefinition> definitions,
        out string? error)
    {
        error = null;
        definitions = default;

        try
        {
            using var document = JsonDocument.Parse(outStatisticsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "outStatistics must be a JSON array.";
                return false;
            }

            var defs = new List<StatisticDefinition>();
            var fieldNames = new HashSet<string>(
                resource.SchemaFields.Select(f => f.Name),
                StringComparer.OrdinalIgnoreCase);
            var fieldTypes = new Dictionary<string, MetadataV2FieldType>(StringComparer.OrdinalIgnoreCase);
            foreach (var schemaField in resource.SchemaFields)
            {
                fieldTypes[schemaField.Name] = schemaField.Type;
            }

            // Also allow the layer's resolved OID field
            var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
            if (string.IsNullOrWhiteSpace(objectIdFieldName))
            {
                objectIdFieldName = FieldNames.ObjectId;
            }

            fieldNames.Add(objectIdFieldName);

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !element.TryGetProperty("statisticType", out _) ||
                    !element.TryGetProperty("onStatisticField", out _) ||
                    !element.TryGetProperty("outStatisticFieldName", out _))
                {
                    error = "Each statistic definition must have statisticType, onStatisticField, and outStatisticFieldName.";
                    return false;
                }

                var statisticTypeStr = FeatureServerJsonMembers.ReadString(element, "statisticType");
                var onField = FeatureServerJsonMembers.ReadString(element, "onStatisticField");
                var outAlias = FeatureServerJsonMembers.ReadString(element, "outStatisticFieldName");

                if (string.IsNullOrWhiteSpace(statisticTypeStr) ||
                    string.IsNullOrWhiteSpace(onField) ||
                    string.IsNullOrWhiteSpace(outAlias))
                {
                    error = "statisticType, onStatisticField, and outStatisticFieldName must not be empty.";
                    return false;
                }

                if (!SqlIdentifier.IsUnicodeIdentifier(outAlias))
                {
                    error = $"outStatisticFieldName '{outAlias}' must start with a letter or underscore and contain only letters, combining marks, digits and underscores, at most 63 bytes.";
                    return false;
                }

                if (!TryParseStatisticType(statisticTypeStr, out var statisticType))
                {
                    error = $"Unsupported statisticType: '{statisticTypeStr}'. Supported types: count, sum, min, max, avg, stddev, var.";
                    return false;
                }

                // The protocol represents a row count as count on "*". Normalize it to
                // the resource's object-id field so every provider emits COUNT on a
                // real column without accepting the wildcard as a general field.
                // DuckDB and Databricks quote OnStatisticField verbatim, and their
                // primary key defaults to "id" (or a custom column), so the canonical
                // name "objectid" is not a column on those layers.
                if (statisticType == StatisticType.Count && onField == "*")
                {
                    onField = objectIdFieldName;
                }

                if (!fieldNames.Contains(onField))
                {
                    error = $"Field '{onField}' does not exist on the layer.";
                    return false;
                }

                // Numeric aggregates (sum/avg/stddev/var) are only meaningful over a
                // numeric column; applying them to a string field is a type mismatch
                // that the database would otherwise raise at execution time as a 500.
                // count/min/max are valid on any comparable type, so they are exempt.
                // ObjectId is always numeric, so its type need not be looked up.
                if (RequiresNumericField(statisticType) &&
                    fieldTypes.TryGetValue(onField, out var onFieldType) &&
                    !IsNumericFieldType(onFieldType))
                {
                    error = $"Statistic '{statisticTypeStr}' requires a numeric field; '{onField}' is not numeric.";
                    return false;
                }

                defs.Add(new StatisticDefinition
                {
                    StatisticType = statisticType,
                    OnStatisticField = onField,
                    OutStatisticFieldName = outAlias,
                    FieldType = fieldTypes.TryGetValue(onField, out var resolvedFieldType)
                        ? resolvedFieldType
                        : string.Equals(onField, objectIdFieldName, StringComparison.OrdinalIgnoreCase)
                            ? MetadataV2FieldType.BigInteger
                            : null
                });
            }

            if (defs.Count == 0)
            {
                error = "outStatistics array must not be empty.";
                return false;
            }

            definitions = defs.ToImmutableArray();
            return true;
        }
        catch (JsonException)
        {
            error = InvalidOutStatisticsJsonMessage;
            return false;
        }
    }

    // Parses a GeoServices `having` expression into structured aggregate
    // conditions. The grammar is deliberately narrow — `AGG(field) OP value`
    // terms joined by AND — so the provider can rebuild a fully parameterized
    // HAVING clause without ever concatenating client text into SQL. Each
    // aggregate must already be declared in outStatistics. Count and the numeric
    // aggregates compare a number. Min/max compare a literal of the statistic
    // field's type, so a string or date is not sent to the provider as a double.
    internal static bool TryParseHavingConditions(
        string having,
        ImmutableArray<StatisticDefinition> statistics,
        MetadataV2Object resource,
        out ImmutableArray<HavingCondition> conditions,
        out string? error)
    {
        error = null;
        conditions = default;

        var fieldTypes = new Dictionary<string, MetadataV2FieldType>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            fieldTypes[field.Name] = field.Type;
        }

        var terms = SplitHavingConjunctions(having);
        var parsed = new List<HavingCondition>();

        foreach (var term in terms.Select(rawTerm => rawTerm.Trim()))
        {
            if (term.Length == 0)
            {
                error = "having must contain one or more 'AGG(field) <op> value' conditions.";
                return false;
            }

            var match = HavingTermRegex().Match(term);
            if (!match.Success)
            {
                error = $"Unsupported having condition: '{term}'. Expected 'AGG(field) <op> value' where AGG is one of count, sum, min, max, avg, stddev, var.";
                return false;
            }

            if (!TryParseStatisticType(match.Groups["agg"].Value, out var statisticType))
            {
                error = $"Unsupported aggregate function in having: '{match.Groups["agg"].Value}'.";
                return false;
            }

            var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
            if (string.IsNullOrWhiteSpace(objectIdFieldName))
            {
                objectIdFieldName = FieldNames.ObjectId;
            }

            var field = match.Groups["field"].Value;
            if (!fieldTypes.ContainsKey(field) &&
                !string.Equals(field, objectIdFieldName, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Field '{field}' referenced in having does not exist on the layer.";
                return false;
            }

            // The aggregate referenced by HAVING must also be requested in
            // outStatistics; ArcGIS clients always pair the two and it lets us
            // reuse the resolved field-type hint for correct numeric casting.
            var matchingStat = statistics.FirstOrDefault(s =>
                s.StatisticType == statisticType &&
                string.Equals(s.OnStatisticField, field, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(matchingStat.OnStatisticField))
            {
                error = $"having condition '{term}' references an aggregate that is not declared in outStatistics.";
                return false;
            }

            if (!TryParseHavingOperator(match.Groups["op"].Value, out var op))
            {
                error = $"Unsupported comparison operator in having: '{match.Groups["op"].Value}'.";
                return false;
            }

            var fieldType = matchingStat.FieldType
                ?? (fieldTypes.TryGetValue(field, out var resolvedType) ? resolvedType : (MetadataV2FieldType?)null);
            if (!TryParseHavingValue(
                    match.Groups["value"].Value,
                    statisticType,
                    fieldType,
                    field,
                    term,
                    out var parsedValue,
                    out error))
            {
                return false;
            }

            parsed.Add(new HavingCondition
            {
                StatisticType = statisticType,
                OnStatisticField = field,
                Operator = op,
                Value = parsedValue.Numeric,
                TextValue = parsedValue.Text,
                TimestampValue = parsedValue.Timestamp,
                DateValue = parsedValue.Date,
                TimeValue = parsedValue.Time,
                FieldType = fieldType
            });
        }

        if (parsed.Count == 0)
        {
            error = "having must contain one or more 'AGG(field) <op> value' conditions.";
            return false;
        }

        conditions = parsed.ToImmutableArray();
        return true;
    }

    private readonly record struct ParsedHavingValue(
        double Numeric,
        string? Text,
        DateTimeOffset? Timestamp,
        DateOnly? Date,
        TimeOnly? Time);

    // Count/sum/avg/stddev/var are numeric even when the source field is not.
    // Min/max keep the field type: a number against a string or date is a client
    // error, and a typed literal is bound as that type rather than as a double.
    private static bool TryParseHavingValue(
        string raw,
        StatisticType statisticType,
        MetadataV2FieldType? fieldType,
        string field,
        string term,
        out ParsedHavingValue parsed,
        out string? error)
    {
        parsed = default;
        error = null;
        if (statisticType is not (StatisticType.Min or StatisticType.Max)
            || fieldType is null
            || IsNumericFieldType(fieldType.Value))
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || !double.IsFinite(number))
            {
                error = $"Invalid numeric value in having condition: '{term}'.";
                return false;
            }

            parsed = new ParsedHavingValue(number, null, null, null, null);
            return true;
        }

        switch (fieldType.Value)
        {
            case MetadataV2FieldType.String:
                if (raw.Length == 0 || raw[0] != '\'' || !TryReadQuotedHavingLiteral(raw, out var text))
                {
                    error = $"having value for string field '{field}' must be a quoted string.";
                    return false;
                }

                parsed = new ParsedHavingValue(0, text, null, null, null);
                return true;
            case MetadataV2FieldType.DateTime:
            case MetadataV2FieldType.TimestampOffset:
                if (!TryParseHavingTimestamp(raw, out var timestamp))
                {
                    error = $"having value for datetime field '{field}' must be an epoch-millisecond integer or a timestamp literal.";
                    return false;
                }

                parsed = new ParsedHavingValue(0, null, timestamp, null, null);
                return true;
            case MetadataV2FieldType.Date:
                if (!TryParseHavingDate(raw, out var date))
                {
                    error = $"having value for date field '{field}' must be an epoch-millisecond integer or a date literal.";
                    return false;
                }

                parsed = new ParsedHavingValue(0, null, null, date, null);
                return true;
            case MetadataV2FieldType.Time:
                if (!TryReadQuotedHavingLiteral(raw, out var timeText)
                    || !TimeOnly.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                {
                    error = $"having value for time field '{field}' must be a time literal.";
                    return false;
                }

                parsed = new ParsedHavingValue(0, null, null, null, time);
                return true;
            default:
                error = $"having comparison is not supported for field '{field}' ({fieldType.Value}).";
                return false;
        }
    }

    private static bool TryParseHavingTimestamp(string raw, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epochMs))
        {
            try
            {
                timestamp = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        return TryReadQuotedHavingLiteral(raw, out var text)
            && DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out timestamp);
    }

    private static bool TryParseHavingDate(string raw, out DateOnly date)
    {
        date = default;
        if (TryParseHavingTimestamp(raw, out var timestamp))
        {
            date = DateOnly.FromDateTime(timestamp.UtcDateTime);
            return true;
        }

        return TryReadQuotedHavingLiteral(raw, out var text)
            && DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool TryReadQuotedHavingLiteral(string raw, out string text)
    {
        text = string.Empty;
        var quoteAt = raw.IndexOf('\'', StringComparison.Ordinal);
        if (quoteAt < 0 || raw[^1] != '\'')
        {
            return false;
        }

        text = raw[(quoteAt + 1)..^1].Replace("''", "'", StringComparison.Ordinal);
        return true;
    }

    private static bool TryParseHavingOperator(string value, out HavingComparisonOperator op)
    {
        switch (value)
        {
            case "=":
                op = HavingComparisonOperator.Equal;
                return true;
            case "<>":
            case "!=":
                op = HavingComparisonOperator.NotEqual;
                return true;
            case ">":
                op = HavingComparisonOperator.GreaterThan;
                return true;
            case ">=":
                op = HavingComparisonOperator.GreaterThanOrEqual;
                return true;
            case "<":
                op = HavingComparisonOperator.LessThan;
                return true;
            case "<=":
                op = HavingComparisonOperator.LessThanOrEqual;
                return true;
            default:
                op = default;
                return false;
        }
    }

    // Parses groupByFieldsForStatistics and validates each name against the
    // layer schema, mirroring the onStatisticField/outFields/orderByFields
    // existence checks. An unvalidated groupBy column would otherwise reach the
    // database and surface as a 500 instead of a structured 400.
    internal static bool TryParseGroupByFields(
        string groupByFieldsForStatistics,
        MetadataV2Object resource,
        out ImmutableArray<string> groupByFields,
        out string? error)
    {
        error = null;
        groupByFields = default;

        var parsed = groupByFieldsForStatistics
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .Where(f => f.Length > 0)
            .ToImmutableArray();
        if (parsed.IsDefaultOrEmpty)
        {
            error = "groupByFieldsForStatistics must contain valid field names.";
            return false;
        }

        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        if (string.IsNullOrWhiteSpace(objectIdFieldName))
        {
            objectIdFieldName = FieldNames.ObjectId;
        }

        var fieldNames = new HashSet<string>(
            resource.SchemaFields.Select(f => f.Name),
            StringComparer.OrdinalIgnoreCase)
        {
            objectIdFieldName
        };

        var missingField = parsed.FirstOrDefault(field => !fieldNames.Contains(field));
        if (missingField != null)
        {
            error = $"Field '{missingField}' referenced in groupByFieldsForStatistics does not exist on the layer.";
            return false;
        }

        groupByFields = parsed;
        return true;
    }

    // Aggregates that compute over numeric magnitudes; applying them to a
    // non-numeric column is a type mismatch. min/max/count operate on any
    // comparable type and are intentionally excluded.
    private static bool RequiresNumericField(StatisticType statisticType) =>
        statisticType is StatisticType.Sum
            or StatisticType.Avg
            or StatisticType.Stddev
            or StatisticType.Var;

    private static bool IsNumericFieldType(MetadataV2FieldType fieldType) =>
        fieldType is MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double
            or MetadataV2FieldType.Float
            or MetadataV2FieldType.Decimal;

    private static bool TryParseStatisticType(string value, out StatisticType statisticType)
    {
        statisticType = default;
        if (string.Equals(value, "count", StringComparison.OrdinalIgnoreCase))
        {
            statisticType = StatisticType.Count;
            return true;
        }

        if (string.Equals(value, "sum", StringComparison.OrdinalIgnoreCase))
        {
            statisticType = StatisticType.Sum;
            return true;
        }

        if (string.Equals(value, "min", StringComparison.OrdinalIgnoreCase))
        {
            statisticType = StatisticType.Min;
            return true;
        }

        if (string.Equals(value, "max", StringComparison.OrdinalIgnoreCase))
        {
            statisticType = StatisticType.Max;
            return true;
        }

        if (string.Equals(value, "avg", StringComparison.OrdinalIgnoreCase))
        {
            statisticType = StatisticType.Avg;
            return true;
        }

        if (string.Equals(value, "stddev", StringComparison.OrdinalIgnoreCase))
        {
            statisticType = StatisticType.Stddev;
            return true;
        }

        if (string.Equals(value, "var", StringComparison.OrdinalIgnoreCase))
        {
            statisticType = StatisticType.Var;
            return true;
        }

        return false;
    }

    // A SQL "data exception" (SQLSTATE class 22) is raised by the database when a
    // value in the executed statement is malformed or out of range — division/mod by
    // zero (22012/22020), numeric overflow (22003), invalid argument to LOG/POWER/SQRT
    // (2201E/2201F/2201G), bad text-to-number CAST (22P02), etc. For a read query these
    // are always driven by client `where`/arithmetic input, so they are client errors
    // (400), not server faults (500). DbException.SqlState is provider-agnostic, so this
    // adapter stays free of any concrete provider dependency.
    private static bool IsClientDataException(DbException exception)
    {
        var sqlState = exception.SqlState;
        return !string.IsNullOrEmpty(sqlState)
            && sqlState.Length >= 2
            && sqlState.StartsWith("22", StringComparison.Ordinal);
    }

    private static bool IsClientSafeInvalidOperation(InvalidOperationException exception)
    {
        if (string.IsNullOrWhiteSpace(exception.Message))
        {
            return false;
        }

        return exception.Message.StartsWith("Invalid query", StringComparison.OrdinalIgnoreCase)
            || exception.Message.StartsWith("Invalid spatial parameters", StringComparison.OrdinalIgnoreCase)
            || exception.Message.StartsWith("Invalid geometry", StringComparison.OrdinalIgnoreCase)
            || exception.Message.StartsWith("Invalid orderByFields", StringComparison.OrdinalIgnoreCase)
            || exception.Message.StartsWith("Unknown orderByFields", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("Geometry is required for nearest neighbor queries", StringComparison.OrdinalIgnoreCase)
            // FeatureProviderQueryRouter raises "Feature provider 'X' does not support Y operations." when
            // the resolved provider's capability bit is false (e.g. MySQL/MariaDB outStatistics, DuckDB
            // edits). The router throws InvalidOperationException rather than NotSupportedException, so
            // the message-prefix check is required to keep these capability mismatches out of the 500 path.
            || exception.Message.Contains("does not support", StringComparison.OrdinalIgnoreCase);
    }

    private const string DistinctScanExceededMessage =
        "returnDistinctValues exceeds the bounded scan for this layer. Narrow the query and retry.";

    private const string DistinctCountRequiresOutFieldsMessage =
        "returnDistinctValues with returnCountOnly requires outFields for this layer.";

    private static int DistinctFallbackScanCap(int maxRecordCount)
        => checked(Math.Max(1, maxRecordCount) * 10);

    private static FeatureQuery BuildDistinctExecutionQuery(
        FeatureQuery query,
        bool shouldApplyDistinct,
        bool providerAppliesDistinct,
        int distinctScanLimit,
        int distinctFallbackCap)
    {
        if (!shouldApplyDistinct)
        {
            return query;
        }

        return providerAppliesDistinct
            ? query with { Limit = distinctScanLimit }
            : query with { Distinct = false, Limit = distinctFallbackCap + 1, Offset = null };
    }

    private async Task<(long Count, string? Error)> ResolveReturnCountAsync(
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        int storageLayerId,
        FeatureQuery query,
        QueryParameters validatedParams,
        int maxRecordCount,
        CancellationToken cancellationToken)
    {
        if (!validatedParams.ReturnDistinctValues)
        {
            var rawCount = await _queryExecutor.CountAsync(
                service, resource, publication, storageLayerId, query, cancellationToken).ConfigureAwait(false);
            return (rawCount, null);
        }

        if (await _queryExecutor.SupportsDistinctValuesAsync(
                service, resource, publication, storageLayerId, cancellationToken).ConfigureAwait(false))
        {
            var distinctCount = await _queryExecutor.CountAsync(
                service, resource, publication, storageLayerId, query, cancellationToken).ConfigureAwait(false);
            return (distinctCount, null);
        }

        var outFields = ParseQueryOutFields(validatedParams.OutFields);
        if (outFields is not { Length: > 0 })
        {
            return (0, DistinctCountRequiresOutFieldsMessage);
        }

        var scanCap = DistinctFallbackScanCap(maxRecordCount);
        var scan = await _queryExecutor.QueryWithValidationAsync(
            service,
            resource,
            publication,
            storageLayerId,
            query with { Distinct = false, Limit = scanCap + 1, Offset = null },
            cancellationToken).ConfigureAwait(false);
        if (scan.Items.Length > scanCap)
        {
            return (0, DistinctScanExceededMessage);
        }

        return (ApplyDistinctValues(scan, outFields).Items.Length, null);
    }

    private static string[]? ParseQueryOutFields(string? outFields)
    {
        if (string.IsNullOrEmpty(outFields))
        {
            return null;
        }

        var parsed = outFields
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(field => field.Trim())
            .Where(field => field.Length > 0)
            .ToArray();
        return parsed.Length == 0 ? null : parsed;
    }

    private static QueryResult<Feature> ApplyDistinctValues(QueryResult<Feature> result, string[] outFields)
    {
        if (result.Items.IsDefaultOrEmpty)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var distinct = ImmutableArray.CreateBuilder<Feature>();

        foreach (var feature in result.Items)
        {
            var key = BuildDistinctKey(feature, outFields);
            if (seen.Add(key))
            {
                distinct.Add(feature);
            }
        }

        return QueryResult<Feature>.Create(distinct.Count, distinct.ToImmutable());
    }

    private static string ResolveTelemetryProtocol(string? requiredProtocol)
        => string.Equals(requiredProtocol, MapServerProtocol, StringComparison.OrdinalIgnoreCase)
            ? HonuaTelemetry.Protocols.MapServer
            : HonuaTelemetry.Protocols.FeatureServer;

    private static QueryResult<Feature> ApplyPaginationWindow(
        QueryResult<Feature> result,
        int? offset,
        int? limit,
        bool scanTruncated = false)
    {
        if (result.Items.IsDefaultOrEmpty)
        {
            return scanTruncated
                ? result with { HasMoreResults = true }
                : result;
        }

        var totalCount = result.Items.Length;
        var effectiveOffset = Math.Max(0, offset ?? 0);
        if (effectiveOffset >= totalCount)
        {
            return QueryResult<Feature>.Create(totalCount, ImmutableArray<Feature>.Empty, scanTruncated);
        }

        var remaining = totalCount - effectiveOffset;
        var effectiveLimit = limit.HasValue
            ? Math.Max(0, limit.Value)
            : remaining;
        var take = Math.Min(remaining, effectiveLimit);
        var pageItems = result.Items
            .Skip(effectiveOffset)
            .Take(take)
            .ToImmutableArray();
        var hasMore = scanTruncated || effectiveOffset + take < totalCount;

        return QueryResult<Feature>.Create(totalCount, pageItems, hasMore);
    }

    private static string BuildDistinctKey(Feature feature, string[] outFields)
    {
        var parts = new string[outFields.Length];
        for (var i = 0; i < outFields.Length; i++)
        {
            var fieldName = outFields[i];
            if (!feature.Attributes.TryGetValue(fieldName, out var value))
            {
                foreach (var (name, candidate) in feature.Attributes)
                {
                    if (name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                    {
                        value = candidate;
                        break;
                    }
                }
            }

            parts[i] = value != null
                ? value switch
                {
                    IConvertible convertible => convertible.ToString(CultureInfo.InvariantCulture),
                    IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                    _ => value.ToString() ?? string.Empty
                }
                : "\0null\0";
        }

        return string.Join("\0", parts);
    }

    // Splits a having expression on the boolean AND conjunction (case-insensitive,
    // with whitespace on both sides). Quoted literals stay intact, including a
    // doubled quote escape and the letters AND inside the literal. OR is
    // intentionally unsupported; aggregate group filters are conjunctive in the
    // Esri contract.
    private static List<string> SplitHavingConjunctions(string having)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < having.Length; i++)
        {
            var c = having[i];
            if (c == '\'')
            {
                current.Append(c);
                if (inQuotes && i + 1 < having.Length && having[i + 1] == '\'')
                {
                    current.Append('\'');
                    i++;
                    continue;
                }

                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && IsHavingAndAt(having, i))
            {
                parts.Add(current.ToString());
                current.Clear();
                i += 3;
                while (i < having.Length && char.IsWhiteSpace(having[i]))
                {
                    i++;
                }

                i--;
                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    private static bool IsHavingAndAt(string text, int index)
    {
        if (index == 0 || !char.IsWhiteSpace(text[index - 1]))
        {
            return false;
        }

        if (index + 4 > text.Length)
        {
            return false;
        }

        return text.AsSpan(index, 3).Equals("AND", StringComparison.OrdinalIgnoreCase)
            && char.IsWhiteSpace(text[index + 3]);
    }

    // Matches one 'AGG(field) <op> value' term. The value is a number, a quoted
    // string, or a date/time literal. It is validated against the statistic type
    // and bound as a parameter; none of the token is concatenated into SQL.
    [GeneratedRegex(
        @"^(?<agg>count|sum|min|max|avg|stddev|var)\s*\(\s*(?<field>(?:[\p{L}_]|[\uD800-\uDBFF][\uDC00-\uDFFF])(?:[\p{L}\p{Mn}\p{Mc}\p{Nd}_]|[\uD800-\uDBFF][\uDC00-\uDFFF])*)\s*\)\s*(?<op>!=|<>|<=|>=|=|<|>)\s*(?<value>-?\d+(?:\.\d+)?|'(?:''|[^'])*'|(?:timestamp|date|time)\s+'(?:''|[^'])*')$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HavingTermRegex();

}
