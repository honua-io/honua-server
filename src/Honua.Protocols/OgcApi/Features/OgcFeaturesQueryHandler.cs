// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Buffers;
using System.IO.Pipelines;
using System.Linq;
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
            var parameters = new OgcFeaturesQueryParameters
            {
                Request = request,
                Filter = filter,
                Limit = limit,
                Offset = offset,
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
            var validationError = OgcFeaturesUtilities.ValidateItemsQueryParameters(request, input.CallerResource);
            if (validationError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: true, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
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

            var unifiedQuery = _queryProcessor.OptimizeQuery(queryAdapterResult.Query.Value, resource);

            var query = _queryProcessor.ToFeatureQuery(unifiedQuery, resource);
            var featureReader = registeredQuery is null
                ? await ResolveReaderAsync(snapshot, service, resource, publication, layerId,
                    FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false)
                : await registeredQuery.ResolveReaderAsync(cancellationToken).ConfigureAwait(false);
            var resolvedStreamingFeatureStore = featureReader as IStreamingFeatureStore;
            var streamingFeatureStore = resolvedStreamingFeatureStore ?? _streamingFeatureStore;

            var effectiveLimit = query.Limit ?? 0;
            var effectiveOffset = query.Offset ?? 0;
            SignalOffsetCap(context.Response, effectiveOffset, effectiveLimit);
            var projectedProperties = query.OutFields?.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            var hiddenFields = GetHiddenFields(resource);
            if (query.OutFields == null && string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
            {
                // Keep the request projection separate so default GML can still stream.
                query = query with
                {
                    OutFields = resource.SchemaFields
                        .Where(field => !field.Hidden && field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
                        .Select(field => field.Name)
                        .ToImmutableArray()
                };
            }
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

            if (hasCompatibleStreamingStore && string.Equals(outputFormat, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase))
            {
                var csvSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
                var csvFieldNames = ResolveCsvFieldNames(csvSchema, projectedProperties);
                return CreateStreamingCsvResult(streamingFeatureStore, new CsvStreamQuery(resource, layerId, query)
                {
                    FieldNames = csvFieldNames,
                    AxisOrder = outputAxisOrder,
                    ProjectedProperties = projectedProperties,
                    CrsUri = outputCrsUri
                }, cancellationToken);
            }

            if (useStreaming)
            {
                // Count at the start of the read. Derive next links from the extra
                // row because writes can occur between this count and the page.
                var countedPage = cacheableFormat && resolvedStreamingFeatureStore is ICountedFeatureStreamReader counted
                    ? await counted.TryOpenCountedPageAsync(layerId, query, cancellationToken).ConfigureAwait(false)
                    : null;
                var snapshotCount = countedPage?.TotalCount ??
                    await featureReader.CountAsync(layerId, query, cancellationToken).ConfigureAwait(false);
                if (countedPage is not null)
                {
                    await AttachCountedPageAsync(context.Response, countedPage).ConfigureAwait(false);
                }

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
                            snapshotCount,
                            outputCrsUri,
                            outputAxisOrder,
                            streamGmlSchemaUrl,
                            collectionId,
                            streamBasePath,
                            effectiveLimit,
                            effectiveOffset,
                            _maxOffset,
                            cancellationToken);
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
                        snapshotCount,
                        outputCrsUri,
                        cancellationToken)
                    {
                        CountedPage = countedPage
                    };
                }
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
            else if (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) &&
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
                        return ToOgcFeature(
                            feature,
                            resource,
                            outputAxisOrder,
                            _geometryServices,
                            projectedProperties,
                            links,
                            featureSchema ??= new GeoJsonFeatureBaseBuilder.PreparedSchema(resource, false));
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
                        return ToOgcFeature(
                            feature,
                            resource,
                            outputAxisOrder,
                            _geometryServices,
                            projectedProperties,
                            links,
                            featureSchema ??= new GeoJsonFeatureBaseBuilder.PreparedSchema(resource, false));
                    })
                    .ToArray();
            }
            else
            {
                featureResult = await featureReader.QueryAsync(layerId, query, cancellationToken);
            }

            var featureItems = pagedFeatureResult?.Items ?? featureResult?.Items;
            var directFeatureWrite = featureItems.HasValue &&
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
                    Schema = new GeoJsonFeatureBaseBuilder.PreparedSchema(resource, false)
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
            if (queryTotalCount is long reportedTotal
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

            var links = BuildItemsLinks(
                request,
                (collectionSegment, baseUrl),
                basePath,
                outputFormat,
                effectiveLimit,
                effectiveOffset,
                _maxOffset,
                queryHasMoreResults);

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
                var csvSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
                var fieldNames = ResolveCsvFieldNames(csvSchema, projectedProperties);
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

            if (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase) &&
                featureReader is IGmlFeatureStore gmlFeatureStore)
            {
                var query = new FeatureQuery
                {
                    ObjectIds = ImmutableArray.Create(objectId),
                    OutFields = ResolveCsvFieldNames(resource, null).ToImmutableArray(),
                    PublicIdAttributeName = hiddenIdAttribute,
                    Limit = 1,
                    SpatialReferenceSrid = resourceSrid,
                    OutputSrid = crsDefinition.Srid,
                    OutputAxisOrder = crsDefinition.AxisOrder
                };
                var gmlResult = await gmlFeatureStore.QueryGmlAsync(layerId, query, cancellationToken);
                stopwatch.Stop();
                OgcFeaturesLog.ItemQueryCompleted(_logger, collectionId, featureId, stopwatch.Elapsed.TotalMilliseconds);
                if (gmlResult.Items.IsDefaultOrEmpty)
                {
                    return StandardErrorHelpers.CreateNotFound(context, $"Feature '{featureId}' not found.");
                }

                HonuaTelemetry.SetSuccess(featureActivity, 1);
                var gml = OgcResponseFormatter.BuildGmlSingleFeature(gmlResult.Items[0], crsDefinition.Uri, crsDefinition.AxisOrder, GetHiddenFields(resource));
                return Results.Text(gml, MediaTypes.Gml);
            }

            Feature responseFeature;
            Feature entityFeature;
            if (crsDefinition.Srid == resourceSrid)
            {
                var loaded = resolvedFeature.Value.IsStorageSnapshot && hiddenIdAttribute is null
                    ? resolvedFeature.Value.Feature
                    : await OgcFeaturesResponseHelpers.LoadFeatureForResponseAsync(
                        featureReader, layerId, resource, objectId, crsDefinition, cancellationToken).ConfigureAwait(false);
                if (!loaded.HasValue)
                {
                    stopwatch.Stop();
                    return StandardErrorHelpers.CreateInternalServerError(context, "Feature response could not be projected.");
                }

                responseFeature = loaded.Value;
                entityFeature = responseFeature;
            }
            else
            {
                // Hash the storage row that this projection was read from. A later
                // GetAsync can observe a newer write and would let If-Match accept a
                // payload the client never saw.
                var consistent = await OgcFeaturesResponseHelpers.LoadProjectedConsistentWithStorageAsync(
                    new OgcFeatureReadTarget
                    {
                        FeatureReader = featureReader,
                        LayerId = layerId,
                        Resource = resource,
                        ObjectId = objectId
                    },
                    crsDefinition,
                    cancellationToken).ConfigureAwait(false);
                if (consistent.Status == ConsistentFeatureReadStatus.NotFound || consistent.Response is null)
                {
                    stopwatch.Stop();
                    return StandardErrorHelpers.CreateInternalServerError(context, "Feature response could not be projected.");
                }

                if (consistent.Status != ConsistentFeatureReadStatus.Found || consistent.Storage is null)
                {
                    stopwatch.Stop();
                    return StandardErrorHelpers.CreateServiceUnavailable(
                        context,
                        "The feature changed while it was being read. Retry the request.",
                        retryAfterSeconds: 1);
                }

                responseFeature = consistent.Response.Value;
                entityFeature = consistent.Storage.Value;
            }

            stopwatch.Stop();
            OgcFeaturesLog.ItemQueryCompleted(_logger, collectionId, featureId, stopwatch.Elapsed.TotalMilliseconds);
            var entityETag = OgcFeatureEntityTag.Compute(entityFeature, _etagService, resource.HiddenSchemaFieldNames());

            var responseFeatureId = OgcFeatureIdentifierResolver.FormatPublicId(responseFeature, resource);
            ImmutableArray<Link>? featureLinks = _ogcFeaturesOptions.IncludeFeatureLinks
                ? OgcFeatureLinkTemplate.Create(request, new(collectionId, outputFormat), cacheBaseUrl).Build(responseFeatureId)
                : null;
            var ogcFeature = ToOgcFeature(responseFeature, resource, crsDefinition.AxisOrder, _geometryServices, null, featureLinks);

            if (string.Equals(outputFormat, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
            {
                var gml = OgcResponseFormatter.BuildGmlSingleFeature(ogcFeature, crsDefinition.Uri, crsDefinition.AxisOrder);
                return Results.Text(gml, MediaTypes.Gml);
            }

            if (string.Equals(outputFormat, MediaTypes.Csv, StringComparison.OrdinalIgnoreCase))
            {
                var csvSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
                var fieldNames = ResolveCsvFieldNames(csvSchema, null);
                var csv = OgcResponseFormatter.BuildCsvResponse([ogcFeature], fieldNames, resource.FindPrimaryIdField()?.Name);
                return Results.Text(csv, MediaTypes.Csv);
            }

            if (cacheableFormat)
            {
                var contentType = string.Equals(outputFormat, MediaTypes.GeoJson, StringComparison.OrdinalIgnoreCase)
                    ? MediaTypes.GeoJson
                    : MediaTypes.Json;
                var payload = JsonSerializer.SerializeToUtf8Bytes(ogcFeature, OgcJsonContext.Default.GeoJsonFeature);
                // Emit the canonical feature version token as the ETag across HTTP protocols;
                // cached entries are already keyed separately per output format and CRS.
                var cachedResponse = new CachedResponse(payload, contentType, entityETag);
                if (canCache && cacheKey != null && ResponseCacheUtilities.ShouldCache(context, _cacheOptions))
                {
                    await _responseCache.SetAsync(cacheKey, cachedResponse, cacheTtl, cancellationToken);
                }

                HonuaTelemetry.SetSuccess(featureActivity, 1);
                return ResponseCacheUtilities.CreateResultFromCachedResponse(context, cachedResponse, _etagService);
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

    private static GeoJsonFeature ToOgcFeature(
        Feature feature,
        MetadataV2Object resource,
        AxisOrder axisOrder,
        OgcFeaturesGeometryServices geometryServices,
        ImmutableHashSet<string>? projectedProperties = null,
        ImmutableArray<Link>? links = null,
        GeoJsonFeatureBaseBuilder.PreparedSchema? schema = null)
        => OmitHiddenIdentifierProperty(OgcGeoJsonFeatureBuilder.Create(
            feature,
            resource,
            axisOrder,
            geometryServices,
            projectedProperties,
            links: links,
            schema: schema), resource, schema);

    private static GeoJsonFeature ToOgcFeature(
        EncodedGeoJsonFeature feature,
        MetadataV2Object resource,
        AxisOrder axisOrder,
        OgcFeaturesGeometryServices geometryServices,
        ImmutableHashSet<string>? projectedProperties = null,
        ImmutableArray<Link>? links = null,
        GeoJsonFeatureBaseBuilder.PreparedSchema? schema = null)
        => OmitHiddenIdentifierProperty(OgcGeoJsonFeatureBuilder.Create(
            feature,
            resource,
            axisOrder,
            geometryServices,
            projectedProperties,
            links: links,
            schema: schema), resource, schema);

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

    // No next link is advertised past Limits:Query:MaxOffset, so the last reachable page says why
    // paging stops there; numberMatched still reports the full total.
    private void SignalOffsetCap(HttpResponse response, int offset, int limit)
    {
        if ((long)offset + limit <= _maxOffset)
        {
            return;
        }

        response.Headers[OffsetCapHeader] = string.Create(
            CultureInfo.InvariantCulture,
            $"Limits:Query:MaxOffset={_maxOffset}; no page beyond this offset is served. Narrow with bbox, datetime or filter, or export the collection.");
    }

    private static ImmutableArray<Link> BuildItemsLinks(
        HttpRequest request,
        (string EscapedId, string? BaseUrl) collection,
        string basePath,
        string outputFormat,
        int limit,
        int? offset,
        int maxOffset,
        bool hasMoreResults)
    {
        var currentOffset = offset.GetValueOrDefault();
        var nextOffset = (long)currentOffset + limit;
        var hasNextPage = hasMoreResults && nextOffset <= maxOffset;
        var pageLinks = (currentOffset > 0 ? 1 : 0) + (hasNextPage ? 1 : 0);
        var formats = OgcFeaturesUtilities.FeatureFormats;
        var links = ImmutableArray.CreateBuilder<Link>(formats.Length + pageLinks + 1);
        new OgcFormatLinks(request, basePath, outputFormat).AppendTo(links, formats, "Items");

        if (currentOffset > 0)
        {
            var prevOffset = Math.Max(0, currentOffset - limit);
            links.Add(Link.Create(
                href: BuildPagedUrl(request, basePath, outputFormat, limit, prevOffset),
                rel: RelationTypes.Prev,
                type: outputFormat,
                title: "Previous page"));
        }

        if (hasNextPage)
        {
            links.Add(Link.Create(
                href: BuildPagedUrl(request, basePath, outputFormat, limit, (int)nextOffset),
                rel: RelationTypes.Next,
                type: outputFormat,
                title: "Next page"));
        }

        // Streams resolve the public URL when emitting their final links.
        var baseUrl = collection.BaseUrl ?? BaseUrlResolver.GetBaseUrl(request);
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{collection.EscapedId}/queryables",
            rel: RelationTypes.Queryables,
            type: MediaTypes.SchemaJson,
            title: "Queryables schema"));

        return links.DrainToImmutable();
    }

    private static string BuildPagedUrl(
        HttpRequest request,
        string basePath,
        string outputFormat,
        int limit,
        int offset)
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
        query["offset"] = offset.ToString(CultureInfo.InvariantCulture);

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

    private static void AppendLinkHeaders(HttpContext context, ImmutableArray<Link> links)
    {
        foreach (var link in links.Where(link => !string.IsNullOrEmpty(link.Href)))
        {
            context.Response.Headers.Append("Link", $"<{link.Href}>; rel=\"{link.Rel}\"");
        }
    }

    internal static async ValueTask AttachCountedPageAsync(HttpResponse response, ICountedFeaturePage page)
    {
        if (page.TotalCount <= StreamingThreshold)
        {
            // The buffered query needs its own admission, even with a pool of one.
            await page.DisposeAsync().ConfigureAwait(false);
            return;
        }

        try
        {
            // Filters can replace a result without executing it.
            response.RegisterForDisposeAsync(page);
        }
        catch
        {
            await page.DisposeAsync().ConfigureAwait(false);
            throw;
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
        private readonly long _numberMatched;
        private readonly string _crsUri;
        private readonly OgcFeaturesGeometryServices _geometryServices;
        private readonly CancellationToken _requestCancellationToken;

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
            long numberMatched,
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
            httpContext.Response.ContentType = _outputFormat;
            httpContext.Response.Headers["Content-Crs"] = FormatContentCrs(_crsUri);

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
            writer.WriteNumber("numberMatched", _numberMatched);
            writer.WriteNumber("numberReturned", page.NumberReturned);
            writer.WritePropertyName("links");
            var links = BuildItemsLinks(httpContext.Request, (Uri.EscapeDataString(_collectionId), null),
                _streamBasePath, _outputFormat, _effectiveLimit, _effectiveOffset, _maxOffset, page.HasMoreResults);
            JsonSerializer.Serialize(writer, links, OgcJsonContext.Default.ImmutableArrayLink);
            writer.WriteString("timeStamp", OgcTimestampFormatter.Format(DateTimeOffset.UtcNow));
            writer.WriteEndObject();
            await FlushAsync(httpContext, writer, cancellationToken).ConfigureAwait(false);
        }

        private async Task<(int NumberReturned, bool HasMoreResults)?> WriteFeaturesAsync(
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
                return (0, false);
            }

            var (payload, plan) = PrepareFeatureWrite(context.Request);
            var numberReturned = 0;
            while (hasFeature && numberReturned < _effectiveLimit)
            {
                var row = enumerator.Current;
                if (plan is not null && !HasNonFiniteAttribute(row))
                {
                    WriteDirectFeature(writer, row, plan);
                }
                else
                {
                    var feature = MaterializeDirectFallbackFeature(row, payload);
                    JsonSerializer.Serialize(writer, feature, OgcJsonContext.Default.GeoJsonFeature);
                }

                numberReturned++;
                // At the page limit, probe for a next row and release the reader before the final flush.
                if (numberReturned < _effectiveLimit && numberReturned % StreamingFlushInterval == 0 &&
                    (await FlushAsync(context, writer, cancellationToken).ConfigureAwait(false)).IsCompleted)
                {
                    return null;
                }
                hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            return (numberReturned, hasFeature);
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
        private readonly long _numberMatched;
        private readonly string _crsUri;
        private readonly AxisOrder _axisOrder;
        private readonly string _gmlApplicationSchemaUrl;
        private readonly string _collectionId;
        private readonly string _streamBasePath;
        private readonly int _effectiveLimit;
        private readonly int _effectiveOffset;
        private readonly int _maxOffset;
        private readonly CancellationToken _requestCancellationToken;

        public StreamingGmlItemsResult(
            IStreamingFeatureStore streamingFeatureStore,
            IReadOnlySet<string> hiddenFields,
            int storageLayerId,
            FeatureQuery query,
            long numberMatched,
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

            var links = BuildItemsLinks(httpContext.Request, (Uri.EscapeDataString(_collectionId), null),
                _streamBasePath, MediaTypes.Gml, _effectiveLimit, _effectiveOffset, _maxOffset, hasMoreResults);
            AppendLinkHeaders(httpContext, links);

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
