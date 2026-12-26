// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Buffers;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Internal;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler(
    OgcFeaturesQueryDependencies dependencies,
    ILogger<OgcFeaturesQueryHandler> logger)
{
    private readonly IFeatureReader _featureReader = dependencies?.FeatureReader
        ?? throw new ArgumentNullException(nameof(dependencies));
    private readonly IStreamingFeatureStore _streamingFeatureStore = dependencies.StreamingFeatureStore;
    private readonly ICrsRegistry _crsRegistry = dependencies.CrsRegistry;
    private readonly OgcFeaturesGeometryServices _geometryServices = dependencies.GeometryServices;
    private readonly IQueryParameterAdapter<OgcFeaturesQueryParameters> _queryParameterAdapter = dependencies.QueryParameterAdapter;
    private readonly IQueryProcessor _queryProcessor = dependencies.QueryProcessor;
    private readonly IResponseCache _responseCache = dependencies.ResponseCache;
    private readonly IETagService _etagService = dependencies.ETagService;
    private readonly CacheOptions _cacheOptions = dependencies.CacheOptions;
    private readonly OgcFeaturesOptions _ogcFeaturesOptions = dependencies.OgcFeaturesOptions;
    private readonly int _maxOffset = dependencies.QueryValidator.QueryLimits.MaxOffset;
    private readonly FeatureProviderQueryRouter? _providerQueryRouter = dependencies.ProviderQueryRouter;
    private readonly ILogger<OgcFeaturesQueryHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private const int StreamingThreshold = 200;
    private const int StreamingFlushInterval = 128;
    private const string OgcFeaturesProtocolName = "OgcFeatures";
    public async Task<IResult> HandleGetItemsAsync(
        string collectionId,
        HttpContext context,
        string? f,
        int? limit,
        int? offset,
        string? bbox,
        string? datetime,
        string? filter,
        string? ids,
        string? properties,
        string? sortby,
        string? crs,
        CancellationToken cancellationToken)
    {
        Activity? featureActivity = null;
        var request = context.Request;

        try
        {
            var routeValidator = context.RequestServices.GetRequiredService<IRouteParameterValidator>();
            var collectionValidation = routeValidator.ValidateCollectionId(context);
            if (!collectionValidation.IsValid || string.IsNullOrWhiteSpace(collectionValidation.Value))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    collectionValidation.ErrorMessage ?? "Collection ID is required.");
            }

            collectionId = collectionValidation.Value!;

            var (validated, collectionError) = await ResolveValidatedCollectionAsync(
                context, collectionId, cancellationToken).ConfigureAwait(false);
            if (collectionError is not null)
            {
                return collectionError;
            }

            var (layerValidation, ogcCacheCollectionId, layerId) = validated;
            var resource = layerValidation.Resource!;
            var publication = layerValidation.Publication!;
            var service = layerValidation.Service;
            var snapshot = layerValidation.Snapshot!;

            TagOgcFeaturesActivity(collectionId, layerId);

            featureActivity = HonuaTelemetry.StartFeatureActivity(
                "query",
                HonuaTelemetry.Protocols.OgcFeatures,
                layerId.ToString(CultureInfo.InvariantCulture),
                context.TraceIdentifier);
            featureActivity?.SetTag(HonuaTelemetry.Tags.CollectionId, collectionId);

            OgcFeaturesLog.ItemsRequested(_logger, collectionId, limit, offset);

            var registeredQuery = await TryPrepareRegisteredQueryAsync(layerValidation, context, cancellationToken)
                .ConfigureAwait(false);
            var cursorParse = ParseCursorParameter(request.Query);
            var cursor = cursorParse.Cursor;
            var parameters = new OgcFeaturesQueryParameters
            {
                Request = request,
                FieldAliases = publication.FieldAliases,
                Filter = filter,
                Limit = limit,
                Offset = offset,
                Cursor = cursor,
                Bbox = bbox,
                Datetime = datetime,
                Ids = ids,
                Properties = properties,
                Sortby = sortby,
                Crs = crs,
                F = f
            };
            var input = registeredQuery is null
                ? await OgcFeaturesQueryInput.ResolveAsync(parameters, resource, cancellationToken).ConfigureAwait(false)
                : OgcFeaturesQueryInput.FromRegisteredQuery(parameters, registeredQuery);
            var callerResource = input.CallerResource;
            var exposedFields = input.ExposedFields;
            var sqlTarget = new OgcItemsSqlQueryTarget
            {
                Resource = callerResource,
                ExposedFields = exposedFields,
                StorageBinding = snapshot.ResolveStorageBinding(publication)
            };
            var (sqlQueryParameters, itemsParamError) = ValidateAndResolveItemsSqlQueryParameters(context, sqlTarget);
            if (itemsParamError is not null)
                return itemsParamError;
            input = input.WithSqlQueryParameterNames(ResolveAllowedOgcSqlQueryParameterNames(sqlTarget));

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: true, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            if (!cursorParse.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(context, cursorParse.Error ?? "Invalid cursor parameter.");
            }

            var sortBinding = !string.IsNullOrWhiteSpace(sortby) && _providerQueryRouter is not null &&
                service is not null && ShouldRouteProviderReader(publication)
                ? snapshot.ResolveStorageBinding(publication)
                : null;
            var queryAdapterResult = await input.ConvertAsync(_queryParameterAdapter, sortBinding, cancellationToken)
                .ConfigureAwait(false);
            if (!queryAdapterResult.IsSuccess || queryAdapterResult.Query == null)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    queryAdapterResult.ErrorMessage ?? "Invalid query parameters.");
            }

            // Validate user-supplied fields before OptimizeQuery adds an internal default
            // OrderBy on the primary identifier, which may be hidden from clients.
            var unifiedQueryValidation = _queryProcessor.ValidateQuery(queryAdapterResult.Query.Value, resource);
            if (!unifiedQueryValidation.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    unifiedQueryValidation.ErrorMessage ?? "Invalid query parameters.");
            }

            var unifiedQuery = OrderForCursor(
                _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, resource), cursor, resource);
            var query = _queryProcessor.ToFeatureQuery(unifiedQuery, resource) with { SqlQueryParameters = sqlQueryParameters };
            var featureReader = registeredQuery is null
                ? await ResolveReaderAsync(snapshot, service, resource, publication, layerId,
                    FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false)
                : await registeredQuery.ResolveReaderAsync(cancellationToken).ConfigureAwait(false);
            var resolvedStreamingFeatureStore = featureReader as IStreamingFeatureStore;
            var streamingFeatureStore = resolvedStreamingFeatureStore ?? _streamingFeatureStore;

            var effectiveLimit = query.Limit ?? 0;
            var effectiveOffset = query.Offset ?? 0;
            var cursorKey = ResolveCursorKey(resource, sortby, snapshot.ResolveStorageBinding(publication));
            var projectedProperties = query.OutFields?.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            query = EnsureGmlOutFields(WidenOutFieldsForComputed(query, exposedFields), callerResource, outputFormat);
            var hiddenFields = GetHiddenFields(resource);
            if (query.OutFields is { } storageFields && resource.FindPrimaryIdField() is { } identifier &&
                !storageFields.Contains(identifier.Name, StringComparer.OrdinalIgnoreCase))
            {
                // Fetch identity for the top-level ID and the next link without expanding the requested response properties.
                query = query with { OutFields = storageFields.Add(identifier.Name) };
                hiddenFields = hiddenFields.Add(identifier.Name);
            }
            var outputAxisOrder = unifiedQuery.OutputCrs?.AxisOrder ?? AxisOrder.EastNorth;
            var outputCrsUri = unifiedQuery.OutputCrs?.Uri ?? "http://www.opengis.net/def/crs/OGC/1.3/CRS84";

            var hasCompatibleStreamingStore = string.IsNullOrEmpty(publication.StorageBindingId) || resolvedStreamingFeatureStore != null;
            var adHocSpatial = SharedCacheResponse.ExcludeIfAdHocSpatial(context, query, filter);
            var requiresCachedRepresentation = !adHocSpatial && ResponseCacheUtilities.ShouldCache(context, _cacheOptions);
            var allowStreaming = hasCompatibleStreamingStore &&
                                 !exposedFields.HasAliasesOrComputed &&
                                 (string.Equals(outputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase) ||
                                 (string.Equals(outputFormat, MediaTypes.Json, StringComparison.OrdinalIgnoreCase) && !requiresCachedRepresentation) ||
                                 (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) &&
                                  featureReader is IGmlFeatureStore));
            var omitExactNumberMatched = _ogcFeaturesOptions.NumberMatchedPolicy == OgcFeaturesNumberMatchedPolicy.OmitWhenExpensive;
            var useStreaming = allowStreaming &&
                               !omitExactNumberMatched &&
                               projectedProperties == null &&
                               effectiveLimit > StreamingThreshold &&
                               !string.Equals(outputFormat, MediaTypes.Html, StringComparison.OrdinalIgnoreCase);

            var cacheableFormat = string.Equals(outputFormat, MediaTypes.Json, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(outputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase);
            var cacheTtl = !useStreaming && cacheableFormat && !adHocSpatial
                ? GetItemsCacheTtl(context)
                : TimeSpan.Zero;
            string? cacheKey = null;
            string? cacheBaseUrl = null;
            if (cacheTtl > TimeSpan.Zero)
            {
                // A configuration reload during the feature read must not change the links
                // rendered under a key already bound to the previous public URL.
                cacheBaseUrl = BaseUrlResolver.GetBaseUrl(request);
                cacheKey = await _responseCache.BindKeyAsync(
                    ResponseCacheUtilities.BuildOgcCollectionKey(ogcCacheCollectionId, request, cacheBaseUrl),
                    cancellationToken);
                var cached = await _responseCache.GetAsync<CachedResponse>(cacheKey, cancellationToken);
                if (cached != null)
                {
                    context.Response.Headers["Content-Crs"] = FormatContentCrs(outputCrsUri);
                    return ResponseCacheUtilities.CreateResultFromCachedResponse(context, cached, _etagService);
                }
            }

            OgcFeaturesLog.ItemsQueryStarted(_logger, collectionId, effectiveLimit, effectiveOffset);
            var stopwatch = Stopwatch.StartNew();
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);

            if (hasCompatibleStreamingStore && string.Equals(outputFormat, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase))
            {
                var csvFieldNames = ResolveExposedCsvFieldNames(callerResource, projectedProperties, exposedFields);
                return CreateStreamingCsvResult(streamingFeatureStore, new CsvStreamQuery(resource, layerId, query)
                {
                    CollectionId = collectionId,
                    Paging = new ItemsPagingState { Limit = effectiveLimit, Offset = effectiveOffset, MaxOffset = _maxOffset, AfterCursor = cursor },
                    CursorKey = cursorKey,
                    FieldNames = csvFieldNames,
                    ExposedFields = exposedFields,
                    AxisOrder = outputAxisOrder,
                    ProjectedProperties = projectedProperties,
                    CrsUri = outputCrsUri,
                    Publication = publication
                }, cancellationToken);
            }

            QueryResult<Feature>? preflightResult = null;
            if (useStreaming)
            {
                var countRequest = new StreamingCountRequest(featureReader, layerId, query);
                var preflight = await countRequest.ReadAsync(context.Response,
                    cacheableFormat ? resolvedStreamingFeatureStore as ICountedFeatureStreamReader : null,
                    cancellationToken).ConfigureAwait(false);
                var snapshotCount = preflight.Total;

                // Avoid streaming for small result sets even when the requested limit is large.
                if (preflight.Buffered is null && snapshotCount > StreamingThreshold)
                {
                    // hasMoreResults is NOT derived from snapshotCount here because there is
                    // a TOCTOU race between the COUNT query and the subsequent stream: concurrent
                    // inserts/deletes change the actual row count, making the next-link wrong.
                    // Instead, the streaming results fetch limit+1 rows and derive hasMoreResults
                    // from whether the extra row exists (cursor-paging pattern).
                    stopwatch.Stop();
                    var estimatedReturned = (int)Math.Min(effectiveLimit, Math.Max(0, snapshotCount - effectiveOffset));
                    OgcFeaturesLog.ItemsQueryCompleted(_logger, collectionId, estimatedReturned, snapshotCount, stopwatch.Elapsed.TotalMilliseconds);
                    HonuaTelemetry.SetSuccess(featureActivity, estimatedReturned);

                    var streamBaseUrl = BaseUrlResolver.GetBaseUrl(context);
                    var streamCollectionSegment = Uri.EscapeDataString(collectionId);
                    var streamBasePath = $"{streamBaseUrl}/ogc/features/collections/{streamCollectionSegment}/items";

                    if (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
                    {
                        var streamGmlSchemaUrl = OgcFeaturesUtilities.BuildGmlApplicationSchemaUrl(streamBaseUrl);
                        return new StreamingGmlItemsResult(
                            streamingFeatureStore,
                            hiddenFields,
                            layerId,
                            query,
                            cursor.HasValue ? null : snapshotCount,
                            outputCrsUri,
                            outputAxisOrder,
                            streamGmlSchemaUrl,
                            collectionId,
                            streamBasePath,
                            effectiveLimit,
                            effectiveOffset,
                            _maxOffset,
                            cancellationToken)
                        {
                            Publication = publication,
                            CursorKey = cursorKey,
                            AfterCursor = cursor
                        };
                    }

                    return new StreamingItemsResult(
                        streamingFeatureStore,
                        resource,
                        layerId,
                        query,
                        collectionId,
                        outputAxisOrder,
                        _geometryServices,
                        projectedProperties,
                        outputFormat,
                        streamBasePath,
                        effectiveLimit,
                        effectiveOffset,
                        _maxOffset,
                        _ogcFeaturesOptions.IncludeFeatureLinks,
                        cursor.HasValue ? null : snapshotCount,
                        outputCrsUri,
                        cancellationToken)
                    {
                        CountedPage = preflight.Page,
                        Publication = publication,
                        CursorKey = cursorKey,
                        AfterCursor = cursor
                    };
                }

                preflightResult = preflight.Buffered;
            }

            var useNativeGeoJson = string.Equals(outputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(outputFormat, MediaTypes.Json, StringComparison.OrdinalIgnoreCase);
            var baseUrl = cacheBaseUrl ?? BaseUrlResolver.GetBaseUrl(context);
            var includeFeatureLinks = _ogcFeaturesOptions.IncludeFeatureLinks;
            var linkTemplate = includeFeatureLinks
                ? OgcFeatureLinkTemplate.Create(request, new(collectionId, outputFormat), baseUrl)
                : null;
            QueryResult<GmlFeature>? gmlResult = null;
            QueryResult<Feature>? featureResult = null;
            QueryResult<EncodedGeoJsonFeature>? encodedResult = null;
            PagedQueryResult<Feature>? pagedFeatureResult = null;
            PagedQueryResult<EncodedGeoJsonFeature>? pagedEncodedResult = null;
            PagedQueryResult<RawGeoJsonFeature>? pagedRawResult = null;
            PagedQueryResult<RawGeoServicesFeature>? pagedRawPointResult = null;
            GeoJsonFeature[] features = [];
            GeoJsonFeatureBaseBuilder.PreparedSchema? featureSchema = null;
            var canUseRawGeoJsonFastPath = omitExactNumberMatched &&
                                           useNativeGeoJson &&
                                           !exposedFields.HasAliasesOrComputed &&
                                           outputAxisOrder == AxisOrder.EastNorth &&
                                           projectedProperties == null &&
                                           !includeFeatureLinks &&
                                           _geometryServices.CanUsePreformattedGeoJson;
            var canUseRawPointGeoJsonFastPath = canUseRawGeoJsonFastPath &&
                                                CanUseRawPointGeoJsonFastPath(resource, query);

            var hasExactTotal = preflightResult.HasValue;
            if (preflightResult is { } exactPage)
            {
                featureResult = exactPage;
            }
            else if (canUseRawPointGeoJsonFastPath &&
                featureReader is IPagedRawGeoServicesFeatureStore rawPointFeatureStore)
            {
                pagedRawPointResult = await rawPointFeatureStore.QueryGeoServicesRawPointPageAsync(
                    layerId, query with { PreferRecordPointAttributes = true }, cancellationToken);
            }
            else if (canUseRawGeoJsonFastPath &&
                featureReader is IPagedRawGeoJsonFeatureStore rawGeoJsonFeatureStore)
            {
                pagedRawResult = await rawGeoJsonFeatureStore.QueryGeoJsonRawPageAsync(layerId, query, cancellationToken);
            }
            else if (!exposedFields.HasAliasesOrComputed &&
                string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) &&
                featureReader is IGmlFeatureStore gmlFeatureStore)
            {
                gmlResult = await gmlFeatureStore.QueryGmlAsync(layerId, query, cancellationToken);
            }
            else if (omitExactNumberMatched && useNativeGeoJson && featureReader is IPagedGeoJsonFeatureStore pagedGeoJsonFeatureStore)
            {
                pagedEncodedResult = await pagedGeoJsonFeatureStore.QueryGeoJsonPageAsync(layerId, query, cancellationToken);
            }
            else if (omitExactNumberMatched && featureReader is IPagedFeatureReader pagedFeatureReader)
            {
                pagedFeatureResult = await pagedFeatureReader.QueryPageAsync(layerId, query, cancellationToken);
            }
            else if (useNativeGeoJson && featureReader is IGeoJsonFeatureStore geoJsonFeatureStore)
            {
                encodedResult = await geoJsonFeatureStore.QueryGeoJsonAsync(layerId, query, cancellationToken);
            }
            else
            {
                featureResult = await featureReader.QueryAsync(layerId, query, cancellationToken);
                hasExactTotal = IsExactEmptyPage(featureReader, query, featureResult.Value);
            }

            var encodedItems = pagedEncodedResult?.Items ?? encodedResult?.Items;
            if (encodedItems.HasValue)
            {
                features = encodedItems.Value
                    .Select(feature =>
                    {
                        ImmutableArray<Link>? links = linkTemplate?.Build(
                            OgcFeatureIdentifierResolver.FormatPublicId(feature, resource));
                        return ToOgcFeature(feature, new OgcFeatureProjection
                        {
                            Resource = resource,
                            AxisOrder = outputAxisOrder,
                            GeometryServices = _geometryServices,
                            ProjectedProperties = projectedProperties,
                            Links = links,
                            Schema = featureSchema ??= new GeoJsonFeatureBaseBuilder.PreparedSchema(resource, false),
                            ExposedFields = exposedFields
                        });
                    })
                    .ToArray();
            }

            var featureItems = pagedFeatureResult?.Items ?? featureResult?.Items;
            var directFeatureWrite = featureItems.HasValue &&
                !exposedFields.HasAliasesOrComputed &&
                (featureResult.HasValue || resource.ReadGeometryType() == MetadataV2GeometryType.Point) &&
                CanUseDirectFeatureWrite(outputFormat, linkTemplate);
            if (featureItems.HasValue && !directFeatureWrite)
            {
                features = MaterializeDirectFallbackFeatures(featureItems.Value, new DirectFeaturePayloadContext
                {
                    Resource = resource,
                    AxisOrder = outputAxisOrder,
                    GeometryServices = _geometryServices,
                    ProjectedProperties = projectedProperties,
                    LinkTemplate = linkTemplate,
                    Schema = new GeoJsonFeatureBaseBuilder.PreparedSchema(resource, false),
                    ExposedFields = exposedFields
                });
            }
            stopwatch.Stop();
            var queryTotalCount = pagedRawPointResult?.TotalCount
                                  ?? pagedRawResult?.TotalCount
                                  ?? pagedEncodedResult?.TotalCount
                                  ?? pagedFeatureResult?.TotalCount
                                  ?? encodedResult?.TotalCount
                                  ?? featureResult?.TotalCount;
            var queryHasMoreResults = pagedRawPointResult?.HasMoreResults
                                      ?? pagedRawResult?.HasMoreResults
                                      ?? pagedEncodedResult?.HasMoreResults
                                      ?? pagedFeatureResult?.HasMoreResults
                                      ?? encodedResult?.HasMoreResults
                                      ?? featureResult?.HasMoreResults
                                      ?? false;
            var numberReturned = pagedRawPointResult?.Items.Length ?? pagedRawResult?.Items.Length ?? gmlResult?.Items.Length ?? featureItems?.Length ?? features.Length;
            if (gmlResult.HasValue)
            {
                queryTotalCount = gmlResult.Value.TotalCount;
                queryHasMoreResults = gmlResult.Value.HasMoreResults;
            }

            // Some readers report the page length as TotalCount.
            // numberMatched must be the match count or be omitted, never the page size.
            if (cursor.HasValue)
            {
                queryTotalCount = null;
            }
            else if (!hasExactTotal && queryTotalCount is long reportedTotal
                && IsPageSizedTotal(reportedTotal, numberReturned, queryHasMoreResults, effectiveOffset))
            {
                queryTotalCount = omitExactNumberMatched
                    ? null
                    : await featureReader.CountAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            }

            OgcFeaturesLog.ItemsQueryCompleted(_logger, collectionId, numberReturned, queryTotalCount, stopwatch.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(featureActivity, numberReturned);

            var collectionSegment = Uri.EscapeDataString(collectionId);
            var basePath = $"{baseUrl}/ogc/features/collections/{collectionSegment}/items";

            var nextCursor = cursorKey is { } key
                ? ResolveNextCursor(key, new ItemsLastRowSource { RawPoints = pagedRawPointResult, RawGeoJson = pagedRawResult, PagedEncoded = pagedEncodedResult, PagedFeatures = pagedFeatureResult, Encoded = encodedResult, Features = featureResult, Gml = gmlResult })
                : null;
            var links = BuildResponseItemsLinks(context, new ItemsLinkTarget(request, collectionId, new ItemsLinkFormat(basePath, outputFormat)) { BaseUrl = baseUrl },
                new ItemsPagingState { Limit = effectiveLimit, Offset = effectiveOffset, MaxOffset = _maxOffset, HasMoreResults = queryHasMoreResults, NextCursor = nextCursor, AfterCursor = cursor });

            context.Response.Headers["Content-Crs"] = FormatContentCrs(outputCrsUri);

            var cacheTarget = new CollectionCacheTarget(outputFormat, cacheKey, cacheTtl);

            if (pagedRawPointResult.HasValue)
            {
                var payload = CreateRawPointFeatureCollectionPayload(
                    pagedRawPointResult.Value.Items,
                    new RawPayloadContext(resource, links, queryTotalCount));
                return await CreateRawCollectionResultAsync(context, payload, cacheTarget);
            }

            if (pagedRawResult.HasValue)
            {
                var payload = CreateRawFeatureCollectionPayload(
                    pagedRawResult.Value.Items,
                    new RawPayloadContext(resource, links, queryTotalCount));
                return await CreateRawCollectionResultAsync(context, payload, cacheTarget);
            }

            if (directFeatureWrite)
            {
                var payload = CreateDirectFeatureCollectionPayload(featureItems!.Value, new()
                {
                    Resource = resource,
                    AxisOrder = outputAxisOrder,
                    GeometryServices = _geometryServices,
                    ProjectedProperties = projectedProperties,
                    Links = links,
                    NumberMatched = queryTotalCount,
                    IdFormat = pagedFeatureResult.HasValue ? FeatureIdFormat.StringOrInteger : FeatureIdFormat.AsProvided
                }, context.Response);
                return await CreateRawCollectionResultAsync(context, payload, cacheTarget);
            }

            var response = OgcGeoJsonFeatureBuilder.CreateCollectionWithOwnedFeatures(features, queryTotalCount, links);

            if (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
            {
                AppendLinkHeaders(context, links);
                var gmlSchemaUrl = OgcFeaturesUtilities.BuildGmlApplicationSchemaUrl(baseUrl);
                var gml = gmlResult.HasValue
                    ? OgcResponseFormatter.BuildGmlFeatureCollection(gmlResult.Value.Items, queryTotalCount, gmlResult.Value.Items.Length, DateTimeOffset.UtcNow, gmlSchemaUrl, outputCrsUri, outputAxisOrder, hiddenFields)
                    : OgcResponseFormatter.BuildGmlFeatureCollection(features, queryTotalCount, features.Length, DateTimeOffset.UtcNow, gmlSchemaUrl, outputCrsUri, outputAxisOrder);
                return Results.Text(gml, MediaTypes.Gml);
            }

            if (string.Equals(outputFormat, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase))
            {
                AppendLinkHeaders(context, links);
                var fieldNames = ResolveExposedCsvFieldNames(callerResource, projectedProperties, exposedFields);
                var csv = OgcResponseFormatter.BuildCsvResponse(features, fieldNames, exposedFields.ExposedIdentifierName(resource));
                return Results.Text(csv, MediaTypes.Csv);
            }

            if (string.Equals(outputFormat, MediaTypes.Html, StringComparison.OrdinalIgnoreCase))
            {
                return OgcResponseFormatter.FormatFeatureResponse(response, OgcJsonContext.Default.FeatureCollection, outputFormat, "Features");
            }

            return await CreateMaterializedCollectionResultAsync(context, response, cacheTarget);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcFeaturesLog.ItemsQueryFailed(_logger, collectionId, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return StandardErrorHelpers.CreateQueryFailure(context, ex, "An error occurred while retrieving items.");
        }
        finally
        {
            DeferredDisposal.Dispose(featureActivity);
        }
    }

    public async Task<IResult> HandleGetItemAsync(
        string collectionId,
        string featureId,
        HttpContext context,
        string? f,
        string? crs,
        CancellationToken cancellationToken)
    {
        Activity? featureActivity = null;
        var request = context.Request;

        try
        {
            var routeValidator = context.RequestServices.GetRequiredService<IRouteParameterValidator>();
            var collectionValidation = routeValidator.ValidateCollectionId(context);
            if (!collectionValidation.IsValid || string.IsNullOrWhiteSpace(collectionValidation.Value))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    collectionValidation.ErrorMessage ?? "Collection ID is required.");
            }

            var featureValidation = routeValidator.ValidateFeatureId(context);
            if (!featureValidation.IsValid || string.IsNullOrWhiteSpace(featureValidation.Value))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    featureValidation.ErrorMessage ?? "Feature ID is required.");
            }

            collectionId = collectionValidation.Value!;
            featureId = featureValidation.Value!;

            var (validated, collectionError) = await ResolveValidatedCollectionAsync(
                context, collectionId, cancellationToken).ConfigureAwait(false);
            if (collectionError is not null)
            {
                return collectionError;
            }

            var (layerValidation, ogcCacheCollectionId, layerId) = validated;
            var resource = layerValidation.Resource!;
            var publication = layerValidation.Publication!;
            var service = layerValidation.Service;
            var snapshot = layerValidation.Snapshot!;

            TagOgcFeaturesActivity(collectionId, layerId);

            featureActivity = HonuaTelemetry.StartFeatureActivity(
                "feature",
                HonuaTelemetry.Protocols.OgcFeatures,
                layerId.ToString(CultureInfo.InvariantCulture),
                context.TraceIdentifier);
            featureActivity?.SetTag(HonuaTelemetry.Tags.CollectionId, collectionId);

            OgcFeaturesLog.ItemRequested(_logger, collectionId, featureId);

            // A JSON/GeoJSON hit is a pure function of the request. Serve it before the
            // feature read. Invalid format or CRS falls through, so a missing feature
            // still returns 404 before those parameter errors.
            var storageBinding = snapshot.ResolveStorageBinding(publication);
            var parameterError = OgcFeaturesUtilities.ValidateItemQueryParameters(request, storageBinding);
            var itemSqlParamsResolution = ResolveOgcItemSqlQueryParameters(request, storageBinding);
            if (!itemSqlParamsResolution.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context, itemSqlParamsResolution.ErrorMessage ?? "Invalid SQL query parameters.");
            }
            string? cacheKey = null;
            string? cacheBaseUrl = null;
            if (parameterError is null
                && OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: true, out var earlyFormat, out _)
                && (string.Equals(earlyFormat, MediaTypes.Json, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(earlyFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase))
                && ResponseCacheUtilities.ShouldCache(context, _cacheOptions))
            {
                var earlyTtl = _cacheOptions.GetQueryTtlWithJitter();
                if (earlyTtl > TimeSpan.Zero)
                {
                    var earlySupportedCrs = await OgcFeaturesUtilities.GetSupportedCrsDefinitionsAsync(
                        resource,
                        _crsRegistry,
                        cancellationToken).ConfigureAwait(false);
                    var earlyCrs = await OgcFeaturesUtilities.TryResolveCrsAsync(
                        crs,
                        earlySupportedCrs,
                        _crsRegistry,
                        cancellationToken).ConfigureAwait(false);
                    if (earlyCrs.IsSuccess)
                    {
                        cacheBaseUrl = BaseUrlResolver.GetBaseUrl(request);
                        cacheKey = await _responseCache.BindKeyAsync(
                            ResponseCacheUtilities.BuildOgcCollectionKey(ogcCacheCollectionId, request, cacheBaseUrl),
                            cancellationToken).ConfigureAwait(false);
                        var earlyCached = await _responseCache.GetAsync<CachedResponse>(cacheKey, cancellationToken)
                            .ConfigureAwait(false);
                        if (earlyCached != null)
                        {
                            context.Response.Headers["Content-Crs"] = FormatContentCrs(earlyCrs.Definition.Uri);
                            return ResponseCacheUtilities.CreateResultFromCachedResponse(context, earlyCached, _etagService);
                        }
                    }
                }
            }

            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
            using var sqlQueryParamsScope = SqlQueryParameterScope.Push(itemSqlParamsResolution.Parameters);
            var featureReader = await ResolveReaderAsync(
                snapshot,
                service,
                resource,
                publication,
                layerId,
                FeatureProviderReadOperation.Query,
                cancellationToken).ConfigureAwait(false);
            var resolvedFeature = await OgcFeatureIdentifierResolver.ResolveAsync(
                featureReader,
                _queryProcessor,
                snapshot,
                publication,
                resource,
                featureId,
                cancellationToken).ConfigureAwait(false);
            if (!resolvedFeature.HasValue)
            {
                return StandardErrorHelpers.CreateNotFound(context, $"Feature '{featureId}' not found.");
            }

            var objectId = resolvedFeature.Value.ObjectId;

            if (parameterError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, parameterError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: true, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            var supportedCrs = await OgcFeaturesUtilities.GetSupportedCrsDefinitionsAsync(
                resource,
                _crsRegistry,
                cancellationToken);
            var crsResolution = await OgcFeaturesUtilities.TryResolveCrsAsync(
                crs,
                supportedCrs,
                _crsRegistry,
                cancellationToken);
            if (!crsResolution.IsSuccess)
            {
                return StandardErrorHelpers.CreateBadRequest(context, crsResolution.Error!);
            }

            var crsDefinition = crsResolution.Definition;

            var cacheableFormat = string.Equals(outputFormat, MediaTypes.Json, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(outputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase);
            var canCache = cacheableFormat && ResponseCacheUtilities.ShouldCache(context, _cacheOptions);
            var cacheTtl = canCache ? _cacheOptions.GetQueryTtlWithJitter() : TimeSpan.Zero;
            if (canCache && cacheTtl <= TimeSpan.Zero)
            {
                canCache = false;
            }

            if (canCache && cacheKey is null)
            {
                cacheBaseUrl = BaseUrlResolver.GetBaseUrl(request);
                cacheKey = await _responseCache.BindKeyAsync(
                    ResponseCacheUtilities.BuildOgcCollectionKey(ogcCacheCollectionId, request, cacheBaseUrl),
                    cancellationToken);
                var cached = await _responseCache.GetAsync<CachedResponse>(cacheKey, cancellationToken);
                if (cached != null)
                {
                    context.Response.Headers["Content-Crs"] = FormatContentCrs(crsDefinition.Uri);
                    return ResponseCacheUtilities.CreateResultFromCachedResponse(context, cached, _etagService);
                }
            }

            OgcFeaturesLog.ItemQueryStarted(_logger, collectionId, featureId);
            var stopwatch = Stopwatch.StartNew();

            var resourceSrid = resource.ReadSrid() ?? 4326;
            var hiddenIdAttribute = OgcFeaturesResponseHelpers.ResolveHiddenPrimaryIdAttributeName(resource);
            context.Response.Headers["Content-Crs"] = FormatContentCrs(crsDefinition.Uri);

            var callerResource = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken)
                .ConfigureAwait(false);
            var exposedFields = OgcExposedFieldMapping.For(callerResource, publication.FieldAliases);

            var responseFeatureId = await QuerySingleItemGmlIfNativeAsync(new SingleItemGmlInput
            {
                Store = !exposedFields.HasAliasesOrComputed &&
                        string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase)
                    ? featureReader as IGmlFeatureStore
                    : null,
                LayerId = layerId,
                ObjectId = objectId,
                Resource = resource,
                HiddenIdAttribute = hiddenIdAttribute,
                ResourceSrid = resourceSrid,
                CrsDefinition = crsDefinition
            }, cancellationToken).ConfigureAwait(false);
            if (responseFeatureId is { Handled: true } gmlOutcome)
            {
                stopwatch.Stop();
                OgcFeaturesLog.ItemQueryCompleted(_logger, collectionId, featureId, stopwatch.Elapsed.TotalMilliseconds);
                if (gmlOutcome.Result is null)
                {
                    return StandardErrorHelpers.CreateNotFound(context, $"Feature '{featureId}' not found.");
                }

                AppendLinkHeaders(context, OgcFeatureLinkTemplate.Create(request, new(collectionId, outputFormat), cacheBaseUrl).Build(featureId));
                HonuaTelemetry.SetSuccess(featureActivity, 1);
                return gmlOutcome.Result;
            }

            var loadedFeatures = await LoadSingleItemFeaturesAsync(new SingleItemLoadInput
            {
                ResolvedFeature = resolvedFeature.Value,
                FeatureReader = featureReader,
                LayerId = layerId,
                Resource = resource,
                ObjectId = objectId,
                HiddenIdAttribute = hiddenIdAttribute,
                ResourceSrid = resourceSrid,
                CrsDefinition = crsDefinition
            }, cancellationToken).ConfigureAwait(false);
            if (loadedFeatures.ErrorKind != SingleItemLoadError.None)
            {
                stopwatch.Stop();
                return loadedFeatures.ErrorKind == SingleItemLoadError.Retry
                    ? StandardErrorHelpers.CreateServiceUnavailable(
                        context, "The feature changed while it was being read. Retry the request.", retryAfterSeconds: 1)
                    : StandardErrorHelpers.CreateInternalServerError(context, "Feature response could not be projected.");
            }

            var responseFeature = loadedFeatures.Response;
            var entityFeature = loadedFeatures.Entity;

            stopwatch.Stop();
            OgcFeaturesLog.ItemQueryCompleted(_logger, collectionId, featureId, stopwatch.Elapsed.TotalMilliseconds);
            var entityETag = OgcFeatureEntityTag.Compute(entityFeature, _etagService, resource);

            var ogcFeature = BuildSingleItemOgcFeature(new SingleItemOgcFeatureInput
            {
                ResponseFeature = responseFeature,
                LinkTemplate = _ogcFeaturesOptions.IncludeFeatureLinks
                    ? OgcFeatureLinkTemplate.Create(request, new(collectionId, outputFormat), cacheBaseUrl)
                    : null,
                Resource = resource,
                AxisOrder = crsDefinition.AxisOrder,
                ExposedFields = exposedFields
            });

            if (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(outputFormat, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase))
            {
                AppendLinkHeaders(context, OgcFeatureLinkTemplate.Create(request, new(collectionId, outputFormat), cacheBaseUrl).Build(featureId));
                return FormatSingleItemTextResult(new SingleItemTextFormat
                {
                    Feature = ogcFeature,
                    OutputFormat = outputFormat,
                    CrsDefinition = crsDefinition,
                    CallerResource = callerResource,
                    Resource = resource,
                    ExposedFields = exposedFields
                });
            }

            if (cacheableFormat)
            {
                var cachedResult = await CreateCachedSingleItemResultAsync(new SingleItemCacheInput
                {
                    Context = context,
                    OgcFeature = ogcFeature,
                    OutputFormat = outputFormat,
                    EntityETag = entityETag,
                    CanCache = canCache,
                    CacheKey = cacheKey,
                    CacheTtl = cacheTtl
                }, cancellationToken).ConfigureAwait(false);
                HonuaTelemetry.SetSuccess(featureActivity, 1);
                return cachedResult;
            }

            HonuaTelemetry.SetSuccess(featureActivity, 1);
            return OgcResponseFormatter.FormatFeatureResponse(ogcFeature, OgcJsonContext.Default.GeoJsonFeature, outputFormat, "Feature");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcFeaturesLog.ItemQueryFailed(_logger, collectionId, ex);
            HonuaTelemetry.RecordException(featureActivity, ex);
            return StandardErrorHelpers.CreateQueryFailure(context, ex, "An error occurred while retrieving the feature.");
        }
        finally
        {
            DeferredDisposal.Dispose(featureActivity);
        }
    }

    private TimeSpan GetItemsCacheTtl(HttpContext context)
    {
        return ResponseCacheUtilities.ShouldCache(context, _cacheOptions)
            ? _cacheOptions.GetQueryTtlWithJitter()
            : TimeSpan.Zero;
    }

    private static GeoJsonFeature OmitHiddenIdentifierProperty(
        GeoJsonFeature feature,
        MetadataV2Object resource,
        GeoJsonFeatureBaseBuilder.PreparedSchema? schema = null)
    {
        // The shared builder preserves custom identifier properties. Publisher visibility
        // still applies to that attribute; the top-level feature identity remains intact.
        var hiddenIdName = schema is not null
            ? schema.HiddenPrimaryIdFieldName
            : resource.FindPrimaryIdField() is { Hidden: true } identifier
                ? identifier.Name
                : null;
        if (hiddenIdName is not null)
        {
            feature.Properties.Remove(hiddenIdName);
        }

        return feature;
    }

    private static ImmutableHashSet<string> GetHiddenFields(MetadataV2Object resource)
        => resource.SchemaFields.Where(field => field.Hidden)
            .Select(field => field.Name).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    private static string[] ResolveCsvFieldNames(
        MetadataV2Object resource,
        ImmutableHashSet<string>? projectedProperties)
    {
        IEnumerable<string> fieldNames = resource.SchemaFields
            .Where(field => !field.Hidden)
            .Where(field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .Select(field => field.Name);
        if (projectedProperties != null)
        {
            fieldNames = fieldNames.Where(projectedProperties.Contains);
        }

        return fieldNames.ToArray();
    }

    private static string FormatContentCrs(string crsUri) => $"<{crsUri}>";

    private ValueTask<FeatureProviderQueryRouter.RegisteredQuery?> TryPrepareRegisteredQueryAsync(
        LayerValidationHelpers.MetadataV2ValidationResult validation, HttpContext context, CancellationToken cancellationToken)
        => _providerQueryRouter is not null && _queryParameterAdapter is OgcFeaturesQueryParameterAdapter
            && validation.ToServiceLayer() is { } layer && ShouldRouteProviderReader(layer.Publication)
            && context.RequestServices.GetService<IFieldMaskSource>() is IRegisteredLayerMaskSource masks
                ? _providerQueryRouter.TryPrepareRegisteredQueryAsync(layer, masks, cancellationToken)
                : default;

    private async Task<IFeatureReader> ResolveReaderAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        int storageLayerId,
        FeatureProviderReadOperation operation,
        CancellationToken cancellationToken)
    {
        if (_providerQueryRouter == null || service == null || !ShouldRouteProviderReader(publication))
        {
            return _featureReader;
        }

        return await _providerQueryRouter
            .ResolveReaderAsync(snapshot, service, resource, publication, storageLayerId, operation, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool ShouldRouteProviderReader(MetadataV2Layer publication)
        => !string.IsNullOrEmpty(publication.StorageBindingId);

    internal static bool IsPageSizedTotal(long reportedTotal, int numberReturned, bool hasMore, int offset)
        => reportedTotal < 0
            || (hasMore && reportedTotal <= numberReturned)
            || (!hasMore && offset > 0 && reportedTotal == numberReturned);

    private static string? ResolveRawPublicIdPropertyName(MetadataV2Object resource)
    {
        var objectIdName = resource.FindPrimaryIdField()?.Name ?? "objectid";
        var visibleFields = resource.SchemaFields
            .Where(field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography));

        var configuredField = visibleFields.FirstOrDefault(
            field => field.Name.Equals(objectIdName, StringComparison.OrdinalIgnoreCase));
        if (configuredField?.Name is { Length: > 0 })
        {
            return configuredField.Name;
        }

        if (!objectIdName.Equals("id", StringComparison.OrdinalIgnoreCase))
        {
            var idField = visibleFields.FirstOrDefault(
                field => field.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
            if (idField?.Name is { Length: > 0 })
            {
                return idField.Name;
            }
        }

        return null;
    }

    private static int EstimateRawFeatureCollectionPayloadCapacity(
        ImmutableArray<RawGeoJsonFeature> features,
        string[] propertyFields,
        ImmutableArray<Link> links)
    {
        const int MinimumCapacity = 8 * 1024;
        const int FixedPayloadOverhead = 512;
        const int PropertyFieldOverhead = 48;
        const int LinkOverhead = 256;
        const int FeatureOverhead = 96;

        long estimated = FixedPayloadOverhead +
                         (propertyFields.Length * PropertyFieldOverhead) +
                         (links.Length * LinkOverhead);
        foreach (var feature in features)
        {
            estimated += (feature.GeometryGeoJson?.Length ?? 4) +
                         (feature.PropertiesJson?.Length ?? 2) +
                         FeatureOverhead;
        }

        return estimated >= int.MaxValue
            ? int.MaxValue
            : Math.Max(MinimumCapacity, (int)estimated);
    }

    private static int EstimateRawPointFeatureCollectionPayloadCapacity(
        ImmutableArray<RawGeoServicesFeature> features,
        string[] propertyFields,
        ImmutableArray<Link> links)
    {
        const int MinimumCapacity = 8 * 1024;
        const int FixedPayloadOverhead = 512;
        const int PropertyFieldOverhead = 48;
        const int LinkOverhead = 256;
        const int FeatureOverhead = 128;

        long estimated = FixedPayloadOverhead +
                         (propertyFields.Length * PropertyFieldOverhead) +
                         (links.Length * LinkOverhead);
        foreach (var feature in features)
        {
            estimated += (feature.AttributesJson?.Length ?? 2) + FeatureOverhead;
        }

        return estimated >= int.MaxValue
            ? int.MaxValue
            : Math.Max(MinimumCapacity, (int)estimated);
    }

    internal static bool CanUseRawPointGeoJsonFastPath(MetadataV2Object resource, FeatureQuery query)
        => resource.ReadGeometryType() == MetadataV2GeometryType.Point &&
           resource.Display?.HasZ != true &&
           query.SpatialFilter?.IsSimpleEnvelope == true;

    internal static void WriteRawPointGeometry(Utf8JsonWriter writer, RawGeoServicesFeature feature)
    {
        if (!feature.X.HasValue || !feature.Y.HasValue ||
            !double.IsFinite(feature.X.Value) || !double.IsFinite(feature.Y.Value))
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("type", "Point");
        writer.WriteStartArray("coordinates");
        writer.WriteNumberValue(feature.X.Value);
        writer.WriteNumberValue(feature.Y.Value);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteValidatedRawGeometry(Utf8JsonWriter writer, string? geometryGeoJson)
    {
        if (string.IsNullOrWhiteSpace(geometryGeoJson))
        {
            writer.WriteNullValue();
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(geometryGeoJson);
            if (OgcGeoJsonGeometryShapeValidator.IsKnownValidGeometry(document.RootElement))
            {
                document.RootElement.WriteTo(writer);
                return;
            }
        }
        catch (JsonException)
        {
            // Stored raw geometry JSON is malformed; fall through to null below rather
            // than surfacing a parser exception for what is effectively invalid data.
        }

        writer.WriteNullValue();
    }

    private static JsonDocument? TryParseJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
            // Malformed JSON is treated as "no object present" rather than an error.
        }

        return null;
    }

    private static void WriteRawFeatureId(
        Utf8JsonWriter writer,
        long objectId,
        string? publicIdJson,
        JsonElement? propertiesElement,
        string? publicIdPropertyName)
    {
        if (TryWriteRawJsonId(writer, publicIdJson))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(publicIdPropertyName) &&
            propertiesElement.HasValue &&
            TryGetJsonPropertyIgnoreCase(propertiesElement.Value, publicIdPropertyName, out var property) &&
            TryWriteJsonElementId(writer, property.Value))
        {
            return;
        }

        writer.WriteNumberValue(objectId);
    }

    private static bool TryWriteRawJsonId(Utf8JsonWriter writer, string? publicIdJson)
    {
        if (string.IsNullOrWhiteSpace(publicIdJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(publicIdJson);
            return TryWriteJsonElementId(writer, document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryWriteJsonElementId(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var longValue))
                {
                    writer.WriteNumberValue(longValue);
                    return true;
                }

                if (value.TryGetDouble(out var doubleValue))
                {
                    writer.WriteNumberValue(doubleValue);
                    return true;
                }

                return false;

            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString());
                return true;

            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                return true;

            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                return true;

            default:
                return false;
        }
    }

    private readonly struct SchemaPropertyWriter(string[] propertyFields, int featureCount)
    {
        private const int MaxCachedNameBytes = 256;

        // On short pages the copies cost more than the repeated name allocations.
        private readonly (string? Name, byte[]? RawName)[] _firstNamesByOrdinal =
            featureCount > 2 && propertyFields.Length > 0 ? new (string?, byte[]?)[propertyFields.Length] : [];

        public string[] PropertyFields { get; } = propertyFields;
        public JsonEncodedText[] EncodedPropertyFields { get; } = EncodePropertyNames(propertyFields);
        public Dictionary<string, JsonElement>? Lookup { get; } = propertyFields.Length == 0
            ? null
            : new(propertyFields.Length, StringComparer.OrdinalIgnoreCase);

        public string GetPropertyName(JsonProperty property, int ordinal)
        {
            if (ordinal >= _firstNamesByOrdinal.Length)
            {
                return property.Name;
            }

            var rawName = JsonMarshal.GetRawUtf8PropertyName(property);
            var (name, firstRawName) = _firstNamesByOrdinal[ordinal];
            if (name is not null)
            {
                return rawName.SequenceEqual(firstRawName) ? name : property.Name;
            }

            name = property.Name;
            if (rawName.Length <= MaxCachedNameBytes)
            {
                // Each row owns its JsonDocument. Keep a copy that survives disposal.
                _firstNamesByOrdinal[ordinal] = (name, rawName.ToArray());
            }

            return name;
        }
    }

    private static void WriteSchemaProperties(
        Utf8JsonWriter writer,
        JsonElement? propertiesElement,
        SchemaPropertyWriter schema)
    {
        writer.WriteStartObject();
        if (!propertiesElement.HasValue || schema.PropertyFields.Length == 0 || schema.Lookup is null)
        {
            writer.WriteEndObject();
            return;
        }

        // Reuse the hoisted case-insensitive name->value lookup across features.
        // TryAdd keeps the first occurrence of a duplicate-case property name,
        // matching the original scan's "first match wins" semantics.
        schema.Lookup.Clear();
        var ordinal = 0;
        foreach (var candidate in propertiesElement.Value.EnumerateObject())
        {
            schema.Lookup.TryAdd(schema.GetPropertyName(candidate, ordinal++), candidate.Value);
        }

        for (var fieldIndex = 0; fieldIndex < schema.PropertyFields.Length; fieldIndex++)
        {
            if (schema.Lookup.TryGetValue(schema.PropertyFields[fieldIndex], out var value))
            {
                writer.WritePropertyName(schema.EncodedPropertyFields[fieldIndex]);
                value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement element, string propertyName, out JsonProperty property)
    {
        foreach (var candidate in element.EnumerateObject())
        {
            if (candidate.NameEquals(propertyName) ||
                string.Equals(candidate.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                property = candidate;
                return true;
            }
        }

        property = default;
        return false;
    }

    private static void AppendLinkHeaders(HttpContext context, ImmutableArray<Link> links)
    {
        foreach (var link in links.Where(link => !string.IsNullOrEmpty(link.Href)))
        {
            var type = string.IsNullOrEmpty(link.Type)
                ? string.Empty
                : $"; type=\"{link.Type.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
            var method = link.Method is null ? string.Empty : $"; method=\"{link.Method}\"";
            context.Response.Headers.Append("Link", $"<{link.Href}>; rel=\"{link.Rel}\"{type}{method}");
        }
    }

    // Cursor-paging streaming result for JSON (GeoJSON / application/json) responses.
    // The query is issued with Limit = effectiveLimit + 1; the extra row determines
    // hasMoreResults without relying on the stale pre-flight COUNT.
    internal sealed class StreamingItemsResult : IResult
    {
        internal ICountedFeaturePage? CountedPage { get; init; }

        private readonly IStreamingFeatureStore _streamingFeatureStore;
        private readonly MetadataV2Object _resource;
        private readonly int _storageLayerId;
        private readonly FeatureQuery _query;
        private readonly string _collectionId;
        private readonly AxisOrder _axisOrder;
        private readonly string _outputFormat;
        private readonly string _streamBasePath;
        private readonly int _effectiveLimit;
        private readonly int _effectiveOffset;
        private readonly int _maxOffset;
        private readonly bool _includeFeatureLinks;
        private readonly ImmutableHashSet<string>? _projectedProperties;
        private readonly long? _numberMatched;
        private readonly string _crsUri;
        private readonly OgcFeaturesGeometryServices _geometryServices;
        private readonly CancellationToken _requestCancellationToken;

        public MetadataV2Layer? Publication { get; init; }
        public ItemsCursorKey? CursorKey { get; init; }
        public long? AfterCursor { get; init; }

        public StreamingItemsResult(
            IStreamingFeatureStore streamingFeatureStore,
            MetadataV2Object resource,
            int storageLayerId,
            FeatureQuery query,
            string collectionId,
            AxisOrder axisOrder,
            OgcFeaturesGeometryServices geometryServices,
            ImmutableHashSet<string>? projectedProperties,
            string outputFormat,
            string streamBasePath,
            int effectiveLimit,
            int effectiveOffset,
            int maxOffset,
            bool includeFeatureLinks,
            long? numberMatched,
            string crsUri,
            CancellationToken requestCancellationToken)
        {
            _streamingFeatureStore = streamingFeatureStore;
            _resource = resource;
            _storageLayerId = storageLayerId;
            // Request limit+1 rows so the streaming loop can detect hasMoreResults from the
            // actual stream rather than from the stale pre-flight COUNT (cursor-paging pattern).
            _query = query with { Limit = effectiveLimit + 1 };
            _collectionId = collectionId;
            _axisOrder = axisOrder;
            _geometryServices = geometryServices;
            _projectedProperties = projectedProperties;
            _outputFormat = outputFormat;
            _streamBasePath = streamBasePath;
            _effectiveLimit = effectiveLimit;
            _effectiveOffset = effectiveOffset;
            _maxOffset = maxOffset;
            _includeFeatureLinks = includeFeatureLinks;
            _numberMatched = numberMatched;
            _crsUri = crsUri;
            _requestCancellationToken = requestCancellationToken;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(Publication);
            httpContext.Response.ContentType = _outputFormat;
            httpContext.Response.Headers["Content-Crs"] = FormatContentCrs(_crsUri);
            SignalOffsetCap(httpContext.Response, CreatePreStreamPagingState());

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                httpContext.RequestAborted,
                _requestCancellationToken);
            var cancellationToken = linkedCts.Token;

            using var writer = new Utf8JsonWriter(httpContext.Response.BodyWriter, new JsonWriterOptions { SkipValidation = true });
            if (await WriteFeaturesAsync(httpContext, writer, cancellationToken).ConfigureAwait(false) is not { } page)
            {
                return;
            }

            // The limit+1 probe can leave the source reader open. Release it before building
            // links and waiting for the client to drain the final response bytes.
            writer.WriteEndArray();
            if (_numberMatched is long matched)
            {
                writer.WriteNumber("numberMatched", matched);
            }
            writer.WriteNumber("numberReturned", page.NumberReturned);
            writer.WritePropertyName("links");
            var links = BuildItemsLinks(
                new ItemsLinkTarget(httpContext.Request, _collectionId, new ItemsLinkFormat(_streamBasePath, _outputFormat)),
                page.HasMoreResults ? CreateMoreResultsPagingState(page.NextCursor) : CreateFinalPagePagingState());
            JsonSerializer.Serialize(writer, links, OgcJsonContext.Default.ImmutableArrayLink);
            writer.WriteString("timeStamp", OgcTimestampFormatter.Format(DateTimeOffset.UtcNow));
            writer.WriteEndObject();
            await FlushAsync(httpContext, writer, cancellationToken).ConfigureAwait(false);
        }

        [RequiresPublishedLayerScope]
        private async Task<(int NumberReturned, bool HasMoreResults, long? NextCursor)?> WriteFeaturesAsync(
            HttpContext context, Utf8JsonWriter writer, CancellationToken cancellationToken)
        {
            await using var page = CountedPage;
            var stream = page?.StreamWithProbeAsync(cancellationToken)
                ?? _streamingFeatureStore.StreamFeaturesAsync(_storageLayerId, _query, cancellationToken);
            await using var enumerator = stream.GetAsyncEnumerator(cancellationToken);
            // Do not commit a FeatureCollection prefix until source admission succeeds.
            var hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);
            WriteCollectionHeader(writer);
            if (!hasFeature)
            {
                return (0, false, null);
            }

            var prepared = PrepareFeatureWrite(context.Request);
            var numberReturned = 0;
            Feature? lastFeature = null;
            while (hasFeature && numberReturned < _effectiveLimit)
            {
                var feature = enumerator.Current;
                WriteStreamedFeature(writer, feature, prepared);
                lastFeature = feature;
                numberReturned++;
                // At the page limit, probe for a next row and release the reader before the final flush.
                if (numberReturned < _effectiveLimit && numberReturned % StreamingFlushInterval == 0 &&
                    (await FlushAsync(context, writer, cancellationToken).ConfigureAwait(false)).IsCompleted)
                {
                    return null;
                }
                hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            return (numberReturned, hasFeature, lastFeature is { } last ? CursorKey?.Of(last) : null);
        }

        private static void WriteStreamedFeature(
            Utf8JsonWriter writer,
            Feature row,
            (DirectFeaturePayloadContext Payload, DirectFeatureWritePlan? Plan) prepared)
        {
            if (prepared.Plan is { } plan && !HasNonFiniteAttribute(row))
            {
                WriteDirectFeature(writer, row, plan);
                return;
            }

            var feature = MaterializeDirectFallbackFeature(row, prepared.Payload);
            JsonSerializer.Serialize(writer, feature, OgcJsonContext.Default.GeoJsonFeature);
        }

        private (DirectFeaturePayloadContext Payload, DirectFeatureWritePlan? Plan) PrepareFeatureWrite(HttpRequest request)
        {
            var payload = CreatePayloadContext(request);
            var plan = CanUseDirectFeatureWrite(_outputFormat, payload.LinkTemplate)
                ? BuildDirectFeatureWritePlan(payload)
                : null;
            return (payload, plan);
        }

        // The buffered writer converts non-finite numbers to null. Preserve the stream
        // serializer's rejection of visible values after applying the usual field mask.
        private static bool HasNonFiniteAttribute(Feature feature)
        {
            foreach (var attribute in feature.Attributes)
            {
                if (attribute.Value is double d && !double.IsFinite(d) ||
                    attribute.Value is float f && !float.IsFinite(f))
                {
                    return true;
                }
            }

            return false;
        }

        private DirectFeaturePayloadContext CreatePayloadContext(HttpRequest request) => new()
        {
            Resource = _resource,
            AxisOrder = _axisOrder,
            GeometryServices = _geometryServices,
            ProjectedProperties = _projectedProperties,
            IdFormat = FeatureIdFormat.StringOrInteger,
            LinkTemplate = _includeFeatureLinks
                ? OgcFeatureLinkTemplate.Create(request, new(_collectionId, _outputFormat))
                : null,
            Schema = new GeoJsonFeatureBaseBuilder.PreparedSchema(_resource, includeAdditionalAttributes: false)
        };

        private static async ValueTask<FlushResult> FlushAsync(
            HttpContext context, Utf8JsonWriter writer, CancellationToken cancellationToken)
        {
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            var result = await context.Response.BodyWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        private ItemsPagingState CreatePreStreamPagingState() => new()
        {
            Limit = _effectiveLimit,
            Offset = _effectiveOffset,
            MaxOffset = _maxOffset,
            HasMoreResults = _numberMatched is long total && (long)_effectiveOffset + _effectiveLimit < total,
            CursorContinuationAvailable = CursorKey.HasValue && _effectiveLimit > 0,
            AfterCursor = AfterCursor
        };

        private ItemsPagingState CreateMoreResultsPagingState(long? nextCursor) => new()
        {
            Limit = _effectiveLimit,
            Offset = _effectiveOffset,
            MaxOffset = _maxOffset,
            HasMoreResults = true,
            NextCursor = nextCursor,
            AfterCursor = AfterCursor
        };

        private ItemsPagingState CreateFinalPagePagingState() => new()
        {
            Limit = _effectiveLimit,
            Offset = _effectiveOffset,
            MaxOffset = _maxOffset,
            HasMoreResults = false,
            AfterCursor = AfterCursor
        };
    }

    // Cursor-paging streaming result for GML responses.
    // GML pagination links go in HTTP headers, which must be set before any body bytes are
    // written.  This result therefore buffers limit+1 rows first, determines hasMoreResults
    // from the buffer, sets headers (including the correct next/prev links), then writes the
    // truncated GML body - avoiding the TOCTOU race that existed when hasMoreResults was
    // derived from a stale pre-flight COUNT.
    private sealed class StreamingGmlItemsResult : IResult
    {
        private readonly IStreamingFeatureStore _streamingFeatureStore;
        private readonly IReadOnlySet<string> _hiddenFields;
        private readonly int _storageLayerId;
        private readonly FeatureQuery _query;
        private readonly long? _numberMatched;
        private readonly string _crsUri;
        private readonly AxisOrder _axisOrder;
        private readonly string _gmlApplicationSchemaUrl;
        private readonly string _collectionId;
        private readonly string _streamBasePath;
        private readonly int _effectiveLimit;
        private readonly int _effectiveOffset;
        private readonly int _maxOffset;
        private readonly CancellationToken _requestCancellationToken;

        public MetadataV2Layer? Publication { get; init; }
        public ItemsCursorKey? CursorKey { get; init; }
        public long? AfterCursor { get; init; }

        public StreamingGmlItemsResult(
            IStreamingFeatureStore streamingFeatureStore,
            IReadOnlySet<string> hiddenFields,
            int storageLayerId,
            FeatureQuery query,
            long? numberMatched,
            string crsUri,
            AxisOrder axisOrder,
            string gmlApplicationSchemaUrl,
            string collectionId,
            string streamBasePath,
            int effectiveLimit,
            int effectiveOffset,
            int maxOffset,
            CancellationToken requestCancellationToken)
        {
            _streamingFeatureStore = streamingFeatureStore;
            _hiddenFields = hiddenFields;
            _storageLayerId = storageLayerId;
            // Request limit+1 rows for the cursor-paging probe (same as StreamingItemsResult).
            _query = query with { Limit = effectiveLimit + 1 };
            _numberMatched = numberMatched;
            _crsUri = crsUri;
            _axisOrder = axisOrder;
            _gmlApplicationSchemaUrl = gmlApplicationSchemaUrl;
            _collectionId = collectionId;
            _streamBasePath = streamBasePath;
            _effectiveLimit = effectiveLimit;
            _effectiveOffset = effectiveOffset;
            _maxOffset = maxOffset;
            _requestCancellationToken = requestCancellationToken;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(Publication);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                httpContext.RequestAborted,
                _requestCancellationToken);
            var cancellationToken = linkedCts.Token;

            // Buffer limit+1 rows to determine hasMoreResults before setting HTTP headers
            // (GML links are emitted as Link headers, which must precede the body).
            var probeStream = _streamingFeatureStore.StreamGmlFeaturesAsync(
                _storageLayerId,
                _query,
                cancellationToken);

            var buffered = new List<GmlFeature>(_effectiveLimit + 1);
            await foreach (var feature in probeStream.WithCancellation(cancellationToken))
            {
                buffered.Add(feature);
                if (buffered.Count > _effectiveLimit)
                {
                    // Got the extra probe row - no need to buffer further.
                    break;
                }
            }

            var hasMoreResults = buffered.Count > _effectiveLimit;
            if (hasMoreResults)
            {
                buffered.RemoveAt(_effectiveLimit);
            }

            // All rows determined; safe to set headers before writing body.
            httpContext.Response.ContentType = MediaTypes.Gml;
            httpContext.Response.Headers["Content-Crs"] = FormatContentCrs(_crsUri);
            // OGC-NumberMatched is a non-standard header; numberMatched and
            // numberReturned are emitted as GML wfs:FeatureCollection attributes
            // by OgcResponseFormatter.StreamGmlFeatureCollectionAsync, which is
            // the spec-compliant location.

            AppendItemsLinkHeaders(
                httpContext,
                new ItemsLinkTarget(httpContext.Request, _collectionId, new ItemsLinkFormat(_streamBasePath, MediaTypes.Gml)),
                new ItemsPagingState { Limit = _effectiveLimit, Offset = _effectiveOffset, MaxOffset = _maxOffset, HasMoreResults = hasMoreResults, NextCursor = CursorKey is { } key && buffered.Count > 0 ? key.Of(buffered[^1]) : null, AfterCursor = AfterCursor });

            await OgcResponseFormatter.StreamGmlFeatureCollectionAsync(
                buffered,
                httpContext.Response.BodyWriter,
                _numberMatched,
                DateTimeOffset.UtcNow,
                _gmlApplicationSchemaUrl,
                _crsUri,
                _axisOrder,
                cancellationToken,
                _hiddenFields);
        }
    }

    private static void TagOgcFeaturesActivity(string collectionId, int layerId)
    {
        var activity = Activity.Current;
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcFeatures);
        activity?.SetTag(HonuaTelemetry.Tags.CollectionId, collectionId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(CultureInfo.InvariantCulture));
    }

    private readonly record struct ValidatedCollectionTarget(
        LayerValidationHelpers.MetadataV2ValidationResult Validation,
        string OgcCacheCollectionId,
        int StorageLayerId);

    private static async Task<(ValidatedCollectionTarget Target, IResult? Error)> ResolveValidatedCollectionAsync(
        HttpContext context,
        string collectionId,
        CancellationToken cancellationToken)
    {
        var layerValidation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            collectionId,
            requiredProtocol: OgcFeaturesProtocolName,
            preferExactPublicationId: true,
            preferAdvertisedCollectionId: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!layerValidation.IsValid)
        {
            return (default, layerValidation.ErrorResult!);
        }

        var resource = layerValidation.Resource!;
        var publication = layerValidation.Publication!;
        var snapshot = layerValidation.Snapshot!;
        if (snapshot.ResolveStorageLayerId(publication, resource) is not { } layerId)
        {
            return (default, StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' has no storage binding."));
        }

        var ogcCacheCollectionId = ResponseCacheUtilities.CanonicalOgcCollectionId(
            publication.Metadata.Id,
            LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, resource));
        return (new ValidatedCollectionTarget(layerValidation, ogcCacheCollectionId, layerId), null);
    }
}
