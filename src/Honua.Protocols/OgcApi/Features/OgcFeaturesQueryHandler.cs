// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Buffers;
using System.Linq;
using System.Text.Json;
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

            var callerResource = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken)
                .ConfigureAwait(false);
            var validationError = OgcFeaturesUtilities.ValidateItemsQueryParameters(request, callerResource, publication.FieldAliases);
            if (validationError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: true, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            if (!TryParseCursorParameter(request.Query, out var cursor, out var cursorError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, cursorError ?? "Invalid cursor parameter.");
            }

            var exposedFields = OgcExposedFieldMapping.For(callerResource, publication.FieldAliases);
            var queryAdapterResult = await _queryParameterAdapter.ConvertAsync(
                new OgcFeaturesQueryParameters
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
                },
                resource,
                cancellationToken);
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

            var unifiedQuery = _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, resource);

            var query = _queryProcessor.ToFeatureQuery(unifiedQuery, resource);
            var featureReader = await ResolveReaderAsync(
                snapshot,
                service,
                resource,
                publication,
                layerId,
                FeatureProviderReadOperation.Query,
                cancellationToken).ConfigureAwait(false);
            var resolvedStreamingFeatureStore = featureReader as IStreamingFeatureStore;
            var streamingFeatureStore = resolvedStreamingFeatureStore ?? _streamingFeatureStore;

            var effectiveLimit = query.Limit ?? 0;
            var effectiveOffset = query.Offset ?? 0;
            var canUseKeysetCursor = CanUseKeysetCursor(resource, sortby);
            var projectedProperties = query.OutFields?.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            query = EnsureGmlOutFields(WidenOutFieldsForComputed(query, exposedFields), callerResource, outputFormat);
            var hiddenFields = GetHiddenFields(resource);
            if (!string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) &&
                query.OutFields is { } storageFields && resource.FindPrimaryIdField() is { } identifier &&
                !storageFields.Contains(identifier.Name, StringComparer.OrdinalIgnoreCase))
            {
                // Fetch identity for the top-level ID without expanding the requested response properties.
                query = query with { OutFields = storageFields.Add(identifier.Name) };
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
            var canCache = cacheTtl > TimeSpan.Zero;

            var cacheKey = canCache
                ? ResponseCacheUtilities.BuildOgcCollectionKey(ogcCacheCollectionId, request)
                : null;

            if (canCache && cacheKey != null)
            {
                cacheKey = await _responseCache.BindKeyAsync(cacheKey, cancellationToken);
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
                var csvSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
                var csvFieldNames = ResolveCsvFieldNames(csvSchema, projectedProperties);
                return CreateStreamingCsvResult(streamingFeatureStore, new CsvStreamQuery(resource, layerId, query)
                {
                    FieldNames = csvFieldNames,
                    AxisOrder = outputAxisOrder,
                    ProjectedProperties = projectedProperties,
                    CrsUri = outputCrsUri,
                    Publication = publication
                }, cancellationToken);
            }

            if (useStreaming)
            {
                // Pre-flight snapshot count used as numberMatched in streaming responses.
                // This value is subject to a TOCTOU race: concurrent inserts or deletes
                // between this COUNT and the stream open can make it stale. Per OGC API
                // Features Part 1 §7.7, numberMatched is OPTIONAL and may be omitted when
                // an exact count cannot be guaranteed. Here it is provided as an advisory
                // snapshot estimate rather than an authoritative exact count (BH4-008).
                // Clients performing paginated ingestion should treat numberMatched as
                // informational. Pagination correctness is derived from the cursor-paging
                // probe (limit+1 rows) below, not from this pre-flight count.
                var snapshotCount = await featureReader.CountAsync(layerId, query, cancellationToken);

                // Avoid streaming for small result sets even when the requested limit is large.
                if (snapshotCount > StreamingThreshold)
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
                            cursor.HasValue ? null : snapshotCount, // advisory snapshot estimate; see comment above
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
                            CanUseKeysetCursor = canUseKeysetCursor,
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
                        cursor.HasValue ? null : snapshotCount, // advisory snapshot estimate; see comment above
                        outputCrsUri,
                        cancellationToken)
                    {
                        Publication = publication,
                        CanUseKeysetCursor = canUseKeysetCursor,
                        AfterCursor = cursor
                    };
                }
            }

            var useNativeGeoJson = string.Equals(outputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(outputFormat, MediaTypes.Json, StringComparison.OrdinalIgnoreCase);
            var includeFeatureLinks = _ogcFeaturesOptions.IncludeFeatureLinks;
            var linkTemplate = includeFeatureLinks
                ? OgcFeatureLinkTemplate.Create(request, new(collectionId, outputFormat))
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

            if (canUseRawPointGeoJsonFastPath &&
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
                features = pagedEncodedResult.Value.Items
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
            else if (omitExactNumberMatched && featureReader is IPagedFeatureReader pagedFeatureReader)
            {
                pagedFeatureResult = await pagedFeatureReader.QueryPageAsync(layerId, query, cancellationToken);
            }
            else if (useNativeGeoJson && featureReader is IGeoJsonFeatureStore geoJsonFeatureStore)
            {
                encodedResult = await geoJsonFeatureStore.QueryGeoJsonAsync(layerId, query, cancellationToken);
                features = encodedResult.Value.Items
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
            else
            {
                featureResult = await featureReader.QueryAsync(layerId, query, cancellationToken);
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

            // SQL Server, Oracle, Redshift, and Snowflake report the page length as TotalCount.
            // numberMatched must be the match count or be omitted, never the page size.
            if (cursor.HasValue)
            {
                queryTotalCount = null;
            }
            else if (queryTotalCount is long reportedTotal
                && IsPageSizedTotal(reportedTotal, numberReturned, queryHasMoreResults, effectiveOffset))
            {
                queryTotalCount = omitExactNumberMatched
                    ? null
                    : await featureReader.CountAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            }

            OgcFeaturesLog.ItemsQueryCompleted(_logger, collectionId, numberReturned, queryTotalCount, stopwatch.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(featureActivity, numberReturned);

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var collectionSegment = Uri.EscapeDataString(collectionId);
            var basePath = $"{baseUrl}/ogc/features/collections/{collectionSegment}/items";

            var nextCursor = canUseKeysetCursor
                ? ResolveLastObjectId(pagedRawPointResult, pagedRawResult, pagedEncodedResult, pagedFeatureResult, encodedResult, featureResult, gmlResult)
                : null;
            var paging = new ItemsPagingState
            {
                Limit = effectiveLimit,
                Offset = effectiveOffset,
                MaxOffset = _maxOffset,
                HasMoreResults = queryHasMoreResults,
                NextCursor = nextCursor,
                AfterCursor = cursor
            };
            SignalOffsetCap(context.Response, paging);

            var links = BuildItemsLinks(
                request,
                collectionId,
                basePath,
                outputFormat,
                paging);

            context.Response.Headers["Content-Crs"] = FormatContentCrs(outputCrsUri);

            var cacheTarget = new CollectionCacheTarget(outputFormat, canCache ? cacheKey : null, cacheTtl);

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
                var fieldNames = ResolveExposedCsvFieldNames(callerResource, projectedProperties, exposedFields);
                var csv = OgcResponseFormatter.BuildCsvResponse(features, fieldNames, resource.FindPrimaryIdField()?.Name);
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
            var parameterError = OgcCommonUtilities.ValidateQueryParameters(
                request, OgcFeaturesUtilities.AllowedQueryParameters.Item);
            string? boundItemCacheKey = null;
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
                        var earlyKey = await _responseCache.BindKeyAsync(
                            ResponseCacheUtilities.BuildOgcCollectionKey(ogcCacheCollectionId, request),
                            cancellationToken).ConfigureAwait(false);
                        var earlyCached = await _responseCache.GetAsync<CachedResponse>(earlyKey, cancellationToken)
                            .ConfigureAwait(false);
                        if (earlyCached != null)
                        {
                            context.Response.Headers["Content-Crs"] = FormatContentCrs(earlyCrs.Definition.Uri);
                            return ResponseCacheUtilities.CreateResultFromCachedResponse(context, earlyCached, _etagService);
                        }

                        boundItemCacheKey = earlyKey;
                    }
                }
            }

            var featureReader = await ResolveReaderAsync(
                snapshot,
                service,
                resource,
                publication,
                layerId,
                FeatureProviderReadOperation.Query,
                cancellationToken).ConfigureAwait(false);

            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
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

            var cacheKey = boundItemCacheKey ?? (canCache
                ? ResponseCacheUtilities.BuildOgcCollectionKey(ogcCacheCollectionId, request)
                : null);

            if (canCache && cacheKey != null && boundItemCacheKey == null)
            {
                cacheKey = await _responseCache.BindKeyAsync(cacheKey, cancellationToken);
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
            var entityETag = OgcFeatureEntityTag.Compute(entityFeature, _etagService, resource.HiddenSchemaFieldNames());

            var ogcFeature = BuildSingleItemOgcFeature(new SingleItemOgcFeatureInput
            {
                ResponseFeature = responseFeature,
                Request = request,
                CollectionId = collectionId,
                OutputFormat = outputFormat,
                Resource = resource,
                AxisOrder = crsDefinition.AxisOrder,
                ExposedFields = exposedFields
            });

            if (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(outputFormat, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase))
            {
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

    internal const string OffsetCapHeader = "Honua-Paging-Limit";
    internal const string CursorQueryParameter = "cursor";

    private readonly record struct ItemsPagingState
    {
        public int Limit { get; init; }
        public int Offset { get; init; }
        public int MaxOffset { get; init; }
        public bool HasMoreResults { get; init; }
        public long? NextCursor { get; init; }
        public long? AfterCursor { get; init; }

        public bool ContinuesWithCursor
            => HasMoreResults && NextCursor.HasValue && (AfterCursor.HasValue || (long)Offset + Limit > MaxOffset);

        public bool StoppedAtOffsetCap
            => HasMoreResults && !AfterCursor.HasValue && (long)Offset + Limit > MaxOffset && !NextCursor.HasValue;
    }

    private static bool CanUseKeysetCursor(MetadataV2Object resource, string? sortby)
        => string.IsNullOrWhiteSpace(sortby)
            && resource.FindPrimaryIdField() is { Type: MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger };

    private static bool TryParseCursorParameter(IQueryCollection query, out long? cursor, out string? error)
    {
        cursor = null;
        error = null;
        if (!query.TryGetValue(CursorQueryParameter, out var raw))
        {
            return true;
        }

        var text = raw.ToString();
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
        {
            cursor = parsed;
            return true;
        }

        error = "cursor must be a non-negative integer.";
        return false;
    }

    private static long? ResolveLastObjectId(
        PagedQueryResult<RawGeoServicesFeature>? rawPoints,
        PagedQueryResult<RawGeoJsonFeature>? rawGeoJson,
        PagedQueryResult<EncodedGeoJsonFeature>? pagedEncoded,
        PagedQueryResult<Feature>? pagedFeatures,
        QueryResult<EncodedGeoJsonFeature>? encoded,
        QueryResult<Feature>? features,
        QueryResult<GmlFeature>? gml)
    {
        if (rawPoints is { Items.Length: > 0 } rp) return rp.Items[^1].Id;
        if (rawGeoJson is { Items.Length: > 0 } rg) return rg.Items[^1].Id;
        if (pagedEncoded is { Items.Length: > 0 } pe) return pe.Items[^1].Id;
        if (pagedFeatures is { Items.Length: > 0 } pf) return pf.Items[^1].Id;
        if (encoded is { Items.Length: > 0 } e) return e.Items[^1].Id;
        if (features is { Items.Length: > 0 } f) return f.Items[^1].Id;
        if (gml is { Items.Length: > 0 } g) return g.Items[^1].Id;
        return null;
    }

    // No next link is advertised past Limits:Query:MaxOffset when cursor continuation cannot be used,
    // so the last reachable page says why paging stops there.
    private static void SignalOffsetCap(HttpResponse response, ItemsPagingState paging)
    {
        if (!paging.StoppedAtOffsetCap)
        {
            return;
        }

        response.Headers[OffsetCapHeader] = string.Create(
            CultureInfo.InvariantCulture,
            $"Limits:Query:MaxOffset={paging.MaxOffset}; no page beyond this offset is served. Narrow with bbox, datetime or filter, or export the collection.");
    }

    private static ImmutableArray<Link> BuildItemsLinks(
        HttpRequest request,
        string collectionId,
        string basePath,
        string outputFormat,
        ItemsPagingState paging)
    {
        var links = OgcCommonUtilities.BuildFormatLinks(
            request,
            basePath,
            outputFormat,
            OgcFeaturesUtilities.FeatureFormats,
            "Items").ToBuilder();

        if (!paging.AfterCursor.HasValue && paging.Offset > 0)
        {
            var prevOffset = Math.Max(0, paging.Offset - paging.Limit);
            links.Add(Link.Create(
                href: BuildPagedUrl(request, basePath, outputFormat, paging.Limit, prevOffset),
                rel: RelationTypes.Prev,
                type: outputFormat,
                title: "Previous page"));
        }

        var nextOffset = (long)paging.Offset + paging.Limit;
        if (paging.HasMoreResults && !paging.AfterCursor.HasValue && nextOffset <= paging.MaxOffset)
        {
            links.Add(Link.Create(
                href: BuildPagedUrl(request, basePath, outputFormat, paging.Limit, (int)nextOffset),
                rel: RelationTypes.Next,
                type: outputFormat,
                title: "Next page"));
        }
        else if (paging.ContinuesWithCursor)
        {
            links.Add(Link.Create(
                href: BuildCursorPagedUrl(request, basePath, outputFormat, (paging.Limit, paging.NextCursor!.Value)),
                rel: RelationTypes.Next,
                type: outputFormat,
                title: "Next page"));
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(request);
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(collectionId)}/queryables",
            rel: RelationTypes.Queryables,
            type: MediaTypes.SchemaJson,
            title: "Queryables schema"));

        return links.ToImmutable();
    }

    private static string BuildCursorPagedUrl(
        HttpRequest request,
        string basePath,
        string outputFormat,
        (int Limit, long Cursor) paging)
        => BuildItemsUrl(request, basePath, outputFormat, paging.Limit, (null, paging.Cursor));

    private static string BuildPagedUrl(
        HttpRequest request,
        string basePath,
        string outputFormat,
        int limit,
        int offset)
        => BuildItemsUrl(request, basePath, outputFormat, limit, (offset, null));

    private static string BuildItemsUrl(
        HttpRequest request,
        string basePath,
        string outputFormat,
        int limit,
        (int? Offset, long? Cursor) paging)
    {
        // Use QueryHelpers.AddQueryString so that both keys and values are properly
        // percent-encoded.  IQueryCollection exposes URL-decoded keys; writing them
        // back with bare string interpolation produces syntactically invalid URLs when
        // a field name contains spaces, '&', '=', or other reserved characters.
        var query = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in request.Query)
        {
            if (string.Equals(key, "offset", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, CursorQueryParameter, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "limit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "f", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(value))
            {
                query[key] = value;
            }
        }

        query["limit"] = limit.ToString(CultureInfo.InvariantCulture);
        if (paging.Offset is { } offset)
        {
            query["offset"] = offset.ToString(CultureInfo.InvariantCulture);
        }
        else if (paging.Cursor is { } cursor)
        {
            query[CursorQueryParameter] = cursor.ToString(CultureInfo.InvariantCulture);
        }

        var formatValue = outputFormat switch
        {
            var format when string.Equals(format, MediaTypes.Json, StringComparison.OrdinalIgnoreCase) => "json",
            var format when string.Equals(format, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase) => "geojson",
            var format when string.Equals(format, MediaTypes.Html, StringComparison.OrdinalIgnoreCase) => "html",
            var format when string.Equals(format, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) => "gml",
            var format when string.Equals(format, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase) => "csv",
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(formatValue))
        {
            query["f"] = formatValue;
        }

        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(basePath, query);
    }

    private static string FormatContentCrs(string crsUri) => $"<{crsUri}>";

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

    private readonly record struct SchemaPropertyWriter(
        string[] PropertyFields,
        JsonEncodedText[] EncodedPropertyFields,
        Dictionary<string, JsonElement>? Lookup);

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
        foreach (var candidate in propertiesElement.Value.EnumerateObject())
        {
            schema.Lookup.TryAdd(candidate.Name, candidate.Value);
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

    // Cursor-paging overload: the caller passes a stream of limit+1 rows (maxFeatures+1 from
    // the provider), and a delegate that produces the final links once hasMoreResults is known.
    // Links are written at the end of the JSON body so hasMoreResults can be deferred until
    // after the stream has been consumed.
    private static async Task StreamFeatureCollectionAsync(
        HttpContext context,
        IAsyncEnumerable<Feature> features,
        MetadataV2Object resource,
        string collectionId,
        AxisOrder axisOrder,
        OgcFeaturesGeometryServices geometryServices,
        ImmutableHashSet<string>? projectedProperties,
        string outputFormat,
        int maxFeatures,
        Func<bool, long?, ImmutableArray<Link>> buildLinks,
        bool includeFeatureLinks,
        long? numberMatched,
        CancellationToken cancellationToken)
    {
        // Do not commit a FeatureCollection prefix until source admission succeeds.
        await using var enumerator = features.GetAsyncEnumerator(cancellationToken);
        var hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);

        using var writer = new Utf8JsonWriter(context.Response.BodyWriter, new JsonWriterOptions
        {
            Indented = false,
            SkipValidation = true
        });

        writer.WriteStartObject();
        writer.WriteString("type", "FeatureCollection");
        writer.WriteStartArray("features");

        var numberReturned = 0;
        var hasMoreResults = false;
        long? lastObjectId = null;
        var featuresSinceFlush = 0;
        GeoJsonFeatureBaseBuilder.PreparedSchema? featureSchema = null;
        var linkTemplate = includeFeatureLinks
            ? OgcFeatureLinkTemplate.Create(context.Request, new(collectionId, outputFormat))
            : null;
        while (hasFeature)
        {
            var feature = enumerator.Current;
            if (numberReturned >= maxFeatures)
            {
                // The limit+1 probe row exists: there is a next page.
                hasMoreResults = true;
                break;
            }

            lastObjectId = feature.Id;
            ImmutableArray<Link>? featureLinks = linkTemplate?.Build(
                OgcFeatureIdentifierResolver.FormatPublicId(feature, resource));
            var ogcFeature = ToOgcFeature(feature, new OgcFeatureProjection
            {
                Resource = resource,
                AxisOrder = axisOrder,
                GeometryServices = geometryServices,
                ProjectedProperties = projectedProperties,
                Links = featureLinks,
                Schema = featureSchema ??= new GeoJsonFeatureBaseBuilder.PreparedSchema(resource, false)
            });
            JsonSerializer.Serialize(writer, ogcFeature, OgcJsonContext.Default.GeoJsonFeature);

            numberReturned++;
            if (++featuresSinceFlush >= StreamingFlushInterval)
            {
                await writer.FlushAsync(cancellationToken);
                await context.Response.BodyWriter.FlushAsync(cancellationToken);
                featuresSinceFlush = 0;
            }

            hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);
        }

        writer.WriteEndArray();
        if (numberMatched.HasValue)
        {
            writer.WriteNumber("numberMatched", numberMatched.Value);
        }
        writer.WriteNumber("numberReturned", numberReturned);
        writer.WritePropertyName("links");
        var links = buildLinks(hasMoreResults, lastObjectId);
        JsonSerializer.Serialize(writer, links, OgcJsonContext.Default.ImmutableArrayLink);

        writer.WriteString("timeStamp", OgcTimestampFormatter.Format(DateTimeOffset.UtcNow));
        writer.WriteEndObject();

        await writer.FlushAsync(cancellationToken);
        // Flush the pipe as well as the JSON writer. The server owns HTTP framing and
        // completes the response after the result and surrounding middleware finish.
        await context.Response.BodyWriter.FlushAsync(cancellationToken);
    }

    private static void AppendLinkHeaders(HttpContext context, ImmutableArray<Link> links)
    {
        foreach (var link in links.Where(link => !string.IsNullOrEmpty(link.Href)))
        {
            context.Response.Headers.Append("Link", $"<{link.Href}>; rel=\"{link.Rel}\"");
        }
    }

    // Cursor-paging streaming result for JSON (GeoJSON / application/json) responses.
    // The query is issued with Limit = effectiveLimit + 1; the extra row determines
    // hasMoreResults without relying on the stale pre-flight COUNT.
    private sealed class StreamingItemsResult : IResult
    {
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
        public bool CanUseKeysetCursor { get; init; }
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
            // OGC-NumberMatched is a non-standard header; numberMatched is written
            // into the FeatureCollection JSON body by StreamFeatureCollectionAsync,
            // which is the spec-compliant location (OGC 17-069r4 §7.14.4).

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                httpContext.RequestAborted,
                _requestCancellationToken);
            var cancellationToken = linkedCts.Token;

            var stream = _streamingFeatureStore.StreamFeaturesAsync(
                _storageLayerId,
                _query,
                cancellationToken);

            await StreamFeatureCollectionAsync(
                httpContext,
                stream,
                _resource,
                _collectionId,
                _axisOrder,
                _geometryServices,
                _projectedProperties,
                _outputFormat,
                _effectiveLimit,
                (hasMore, lastObjectId) => BuildItemsLinks(httpContext.Request, _collectionId, _streamBasePath, _outputFormat, new ItemsPagingState
                {
                    Limit = _effectiveLimit,
                    Offset = _effectiveOffset,
                    MaxOffset = _maxOffset,
                    HasMoreResults = hasMore,
                    NextCursor = CanUseKeysetCursor ? lastObjectId : null,
                    AfterCursor = AfterCursor
                }),
                _includeFeatureLinks,
                _numberMatched,
                cancellationToken);
        }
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
        public bool CanUseKeysetCursor { get; init; }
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

            var paging = new ItemsPagingState
            {
                Limit = _effectiveLimit,
                Offset = _effectiveOffset,
                MaxOffset = _maxOffset,
                HasMoreResults = hasMoreResults,
                NextCursor = CanUseKeysetCursor && buffered.Count > 0 ? buffered[^1].Id : null,
                AfterCursor = AfterCursor
            };
            SignalOffsetCap(httpContext.Response, paging);
            var links = BuildItemsLinks(httpContext.Request, _collectionId, _streamBasePath, MediaTypes.Gml, paging);
            AppendLinkHeaders(httpContext, links);

            await OgcResponseFormatter.StreamGmlFeatureCollectionAsync(
                buffered,
                httpContext.Response.BodyWriter,
                _numberMatched ?? 0,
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
