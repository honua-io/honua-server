// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.OData.Services;

internal sealed record ODataSearchRequest(
    int LayerId,
    string SearchExpression,
    string BaseUrl)
{
    public int? Top { get; init; }
    public int? Skip { get; init; }
    public bool? Count { get; init; }
    public string? Filter { get; init; }
    public string? OrderBy { get; init; }
    public string? Select { get; init; }
    public string? Expand { get; init; }
    public string? Format { get; init; }
    public BoundingBox? Bbox { get; init; }
    public HttpContext? Context { get; init; }
}

internal sealed record ODataApplyRequest(
    int LayerId, string Expression, string? Filter, string BaseUrl, HttpContext? Context)
{
    public ODataApplyResultOptions? ResultOptions { get; init; }
    public BoundingBox? Bbox { get; init; }
}

internal readonly record struct ODataLayerReadRequest(
    int LayerId, HttpContext? Context, bool RequireCount = false, bool RequireTextSearch = false);

internal sealed record ODataSearchDependencies(
    IFeatureReader FeatureReader,
    IRelationshipStore RelationshipStore,
    IStreamingFeatureStore StreamingFeatureStore,
    IGeometryService GeometryService,
    ICrsRegistry CrsRegistry,
    IMetadataV2GraphProvider GraphProvider,
    ODataFeatureProviderResolver ProviderResolver,
    IOptions<ODataOptions> Options);

internal sealed partial class ODataSearchService
{
    private const int MaxSearchTerms = 8;
    private const int MaxSearchTermLength = 128;
    private const int MaxSearchableStringFields = 16;

    private readonly IFeatureReader _featureReader;
    private readonly IRelationshipStore _relationshipStore;
    private readonly IStreamingFeatureStore _streamingFeatureStore;
    private readonly IGeometryService _geometryService;
    private readonly ICrsRegistry _crsRegistry;
    private readonly ODataQueryService _queryService;
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly ODataFeatureProviderResolver _providerResolver;
    private readonly int _maxApplyInputRows;
    private readonly int _maxExpandedRows;

    public ODataSearchService(ODataSearchDependencies dependencies, ODataQueryService queryService)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _featureReader = dependencies.FeatureReader;
        _relationshipStore = dependencies.RelationshipStore;
        _streamingFeatureStore = dependencies.StreamingFeatureStore;
        _geometryService = dependencies.GeometryService;
        _crsRegistry = dependencies.CrsRegistry;
        _queryService = queryService;
        _graphProvider = dependencies.GraphProvider;
        _providerResolver = dependencies.ProviderResolver;
        _maxApplyInputRows = dependencies.Options.Value.MaxApplyInputRows;
        _maxExpandedRows = dependencies.Options.Value.MaxPageSize;
    }

    public Task<ODataSearchResult> HandleSearchAsync(
        ODataSearchRequest request,
        CancellationToken cancellationToken = default)
        => ExecuteSearchAsync(request, cancellationToken);

    private async Task<ODataSearchResult> ExecuteSearchAsync(
        ODataSearchRequest request,
        CancellationToken cancellationToken)
    {
        var layerId = request.LayerId;
        var searchExpression = request.SearchExpression;
        var baseUrl = request.BaseUrl;
        var top = request.Top;
        var skip = request.Skip;
        var count = request.Count;
        var filter = request.Filter;
        var orderby = request.OrderBy;
        var select = request.Select;
        var expand = request.Expand;
        var context = request.Context;
        var bbox = request.Bbox;
        if (string.IsNullOrWhiteSpace(searchExpression))
        {
            throw new ArgumentException("$search parameter is required.");
        }

        var resolvedLayer = await ResolveODataLayerAsync(new(layerId, context, count == true, true), cancellationToken).ConfigureAwait(false);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resolvedLayer.Publication);
        var resource = context is not null
            ? await CallerVisibleSchema.HideMaskedFieldsAsync(context, resolvedLayer.Resource, cancellationToken).ConfigureAwait(false)
            : resolvedLayer.Resource;
        var srid = resource.ReadSrid() ?? 4326;

        // Build a text search query using PostgreSQL full-text search
        var searchTerms = ParseSearchExpression(searchExpression);
        var termCount = searchTerms.Sum(group => group.Count);
        if (termCount > MaxSearchTerms)
        {
            throw new ArgumentException($"$search supports at most {MaxSearchTerms} terms.");
        }

        var textSearchFilter = BuildTextSearchCondition(searchTerms, resource);
        await ThrowOnUnsupportedSridAsync([filter], cancellationToken).ConfigureAwait(false);

        var (query, queryError) = await _queryService.BuildFeatureQueryAsync(
            filter,
            orderby,
            top ?? 1000,
            skip,
            resource,
            select,
            expand,
            count,
            bbox: bbox,
            cancellationToken: cancellationToken, publicLayerId: resolvedLayer.PublicLayerId).ConfigureAwait(false);
        if (queryError != null)
        {
            throw new ArgumentException(queryError);
        }

        query = ReferenceEquals(resolvedLayer.Reader, _featureReader)
            ? ODataSqlFragmentMergeHelper.Merge(query, textSearchFilter)
            : query with
            {
                TextSearch = new FeatureTextSearch(
                    resource.VisibleSchemaFields().Where(field => field.Type == MetadataV2FieldType.String)
                        .Select(field => field.Name).Take(MaxSearchableStringFields).ToArray(),
                    searchTerms.Select(group => (IReadOnlyList<FeatureSearchTerm>)group
                        .Select(term => new FeatureSearchTerm(term.term, term.isNegated)).ToArray()).ToArray())
            };

        // Probe one row past the page so @odata.nextLink does not depend on TotalCount.
        // The adapter already clamped $top, so the +1 is applied to the built query.
        var pageLimit = query.Limit ?? top ?? 1000;
        var executedQuery = pageLimit > 0 && pageLimit < int.MaxValue
            ? query with { Limit = pageLimit + 1 }
            : query;
        var result = await resolvedLayer.Reader.QueryAsync(resolvedLayer.StorageLayerId, executedQuery, cancellationToken).ConfigureAwait(false);
        var hasMoreResults = result.Items.Length > pageLimit;
        if (hasMoreResults)
        {
            result = result with { Items = result.Items[..pageLimit] };
        }

        // Some provider readers report only the current page size in TotalCount.
        // Resolve a requested total explicitly using the same search and filter predicates.
        var totalCount = count == true
            ? await resolvedLayer.Reader.CountAsync(resolvedLayer.StorageLayerId,
                query with { Limit = null, Offset = null }, cancellationToken).ConfigureAwait(false)
            : (long?)null;
        var axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
            _crsRegistry,
            srid,
            cancellationToken).ConfigureAwait(false);

        var hiddenFields = resource.HiddenSchemaFieldNames();
        var includeContext = context is null || ODataUtilityService.ShouldIncludeContext(context.Request, request.Format);
        var propertyTypes = includeContext
            ? ODataDynamicPropertyTypes.From(resource)
            : ODataDynamicPropertyTypes.None;

        // Convert features to OData format
        var featuresData = result.Items.Select(feature => ODataUtilityService.BuildFeaturePayload(
            new ODataUtilityService.ODataFeaturePayloadRequest
            {
                LayerId = resolvedLayer.PublicLayerId,
                Feature = feature,
                Geometry = ODataGeometryConverter.ConvertWkbToGeometry(
                    _geometryService,
                    feature.Geometry,
                    srid,
                    axisOrder),
                HiddenFields = hiddenFields,
                PropertyTypes = propertyTypes
            })).ToArray();

        if (!string.IsNullOrWhiteSpace(expand))
        {
            var objectIds = result.Items.Select(feature => feature.Id).ToArray();
            var expanded = await ProcessExpandCoreAsync(
                new ExpandExecutionInput(expand, resource, resolvedLayer.StorageLayerId, objectIds)
                {
                    Context = context,
                    Format = request.Format
                },
                cancellationToken).ConfigureAwait(false);

            foreach (var featureData in featuresData)
            {
                if (!featureData.TryGetValue("ObjectId", out var objectIdValue) ||
                    !TryConvertObjectId(objectIdValue, out var objectId))
                {
                    continue;
                }

                if (!expanded.TryGetValue(objectId, out var relatedValues))
                {
                    continue;
                }

                foreach (var relation in relatedValues)
                {
                    featureData[relation.Key] = relation.Value;
                }
            }
        }

        var selected = string.IsNullOrWhiteSpace(select)
            ? featuresData.Cast<object>().ToArray()
            : _queryService.ApplyFieldSelection(featuresData, select);

        string? nextLink = null;
        if (hasMoreResults &&
            context is not null &&
            ODataUtilityService.TryGetContinuationTop(top, result.Items.Length, out var continuationTop))
        {
            var nextSkip = ODataUtilityService.CalculateNextSkip(skip ?? 0, pageLimit);
            nextLink = ODataUtilityService.GenerateNextLink(
                context.Request,
                nextSkip,
                continuationTop,
                filter,
                select,
                orderby,
                count,
                expand,
                format: request.Format,
                search: searchExpression);
        }

        return new ODataSearchResult
        {
            Context = includeContext
                ? ODataUtilityService.BuildContextUrl(
                    baseUrl,
                    "Features",
                    select: select,
                    expand: ResolveEffectiveExpandForContext(expand, resource))
                : null,
            Count = totalCount,
            Value = selected,
            NextLink = nextLink
        };
    }

    public async Task<ODataAggregationResult> HandleApplyAsync(
        ODataApplyRequest request,
        CancellationToken cancellationToken = default)
    {
        var (layerId, applyExpression, filter, baseUrl, context) = request;
        if (string.IsNullOrWhiteSpace(applyExpression))
        {
            throw new ArgumentException("$apply parameter is required.");
        }

        var resolvedLayer = await ResolveODataLayerAsync(new(layerId, context), cancellationToken).ConfigureAwait(false);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(resolvedLayer.Publication);
        var resource = context is not null
            ? await CallerVisibleSchema.HideMaskedFieldsAsync(context, resolvedLayer.Resource, cancellationToken).ConfigureAwait(false)
            : resolvedLayer.Resource;
        // Validate the terminal transform of the $apply pipeline (e.g. the groupby in
        // filter(...)/groupby(...)); leading filter segments are field-validated when their
        // OData filter is translated to SQL during processing.
        var parsedSegments = ParseApplyPipeline(applyExpression);
        var aggregation = parsedSegments[^1];
        ODataApplyFieldRules.Validate(aggregation, resource);
        var applyFilters = parsedSegments
            .Where(parsed => parsed.Type == AggregationType.Filter)
            .Select(parsed => parsed.FilterExpression)
            .Prepend(filter);
        await ThrowOnUnsupportedSridAsync(applyFilters, cancellationToken).ConfigureAwait(false);

        var result = await RunApplyHandlerAsync(request, (resolvedLayer, resource, aggregation), cancellationToken).ConfigureAwait(false);
        var shapeOptions = request.ResultOptions is { Filter.Length: > 0 } opts
            ? opts with { ApplyFilter = _queryService.ApplyBasicFilter }
            : request.ResultOptions;
        return ODataApplyResultShaper.Shape(
            result,
            new(aggregation, ODataDecimalText.FieldsOf(resource)),
            shapeOptions);
    }

    [RequiresPublishedLayerScope]
    private Task<ODataAggregationResult> RunApplyHandlerAsync(
        ODataApplyRequest request,
        (ResolvedODataLayer Layer, MetadataV2Object Resource, ParsedAggregation Aggregation) context,
        CancellationToken cancellationToken)
    {
        var reader = context.Layer.Reader;
        var stream = ReferenceEquals(reader, _featureReader)
            ? _streamingFeatureStore
            : reader as IStreamingFeatureStore;
        var handler = new ODataAggregationHandler(reader, stream, _queryService, _maxApplyInputRows);
        return handler.ProcessAggregationAsync(
            new ODataAggregationRequest(context.Layer.StorageLayerId, context.Resource, request.Expression)
            {
                BaseUrl = request.BaseUrl,
                Filter = request.Filter,
                PublicLayerId = context.Layer.PublicLayerId,
                Bbox = request.Bbox
            },
            cancellationToken);
    }

    private static ParsedAggregation[] ParseApplyPipeline(string applyExpression)
    {
        var segments = ODataAggregationHandler.SplitApplyTransforms(applyExpression);
        var parsedSegments = segments.Select(ODataAggregationHandler.ParseApplyExpression).ToArray();
        if (parsedSegments[..^1].Any(parsed => parsed.Type != AggregationType.Filter))
        {
            throw new ArgumentException(
                $"Unsupported $apply transformation pipeline: only leading filter(...) transforms may precede '{segments[^1]}'.");
        }

        return parsedSegments;
    }

    private async Task ThrowOnUnsupportedSridAsync(IEnumerable<string?> odataFilters, CancellationToken cancellationToken)
    {
        var sridError = await ODataGeometrySridGuard
            .FindUnsupportedSridErrorAsync(_crsRegistry, odataFilters, cancellationToken)
            .ConfigureAwait(false);
        if (sridError != null)
        {
            throw new ArgumentException(sridError);
        }
    }

    private static SqlFragment BuildTextSearchCondition(
        List<List<(string term, bool isNegated, bool isPhrase)>> terms,
        MetadataV2Object resource)
    {
        if (terms.Count == 0)
        {
            return new SqlFragment("1=1", Array.Empty<object?>()); // No search terms, match all
        }

        // Get visible text-searchable fields from the canonical resource schema.
        var textFields = resource.VisibleSchemaFields()
            .Where(f => f.Type == MetadataV2FieldType.String)
            .Select(f => f.Name)
            .Take(MaxSearchableStringFields)
            .ToList();

        if (textFields.Count == 0)
        {
            return new SqlFragment("1=0", Array.Empty<object?>()); // No text fields to search
        }

        var groupConditions = new List<string>();
        var parameters = new List<object?>();
        var paramIndex = 0;

        foreach (var group in terms)
        {
            if (group.Count == 0)
            {
                continue;
            }

            var groupParts = new List<string>();

            foreach (var (term, isNegated, isPhrase) in group)
            {
                var escapedTerm = EscapeLikeTerm(term);
                var likePattern = $"%{escapedTerm}%";
                var termParameter = $"@p{paramIndex++}";
                parameters.Add(likePattern);

                var fieldConditions = textFields
                    .Select(f =>
                    {
                        var escapedField = f.Replace("'", "''", StringComparison.Ordinal);
                        return $"COALESCE(attributes->>'{escapedField}', '') ILIKE {termParameter} ESCAPE '\\'";
                    })
                    .ToList();

                var condition = $"({string.Join(" OR ", fieldConditions)})";

                if (isNegated)
                {
                    condition = $"NOT {condition}";
                }

                groupParts.Add(condition);
            }

            if (groupParts.Count == 0)
            {
                continue;
            }

            var groupCondition = groupParts.Count == 1
                ? groupParts[0]
                : $"({string.Join(" AND ", groupParts)})";

            groupConditions.Add(groupCondition);
        }

        if (groupConditions.Count == 0)
        {
            return new SqlFragment("1=1", parameters);
        }

        return new SqlFragment(string.Join(" OR ", groupConditions), parameters);
    }

    private static string EscapeLikeTerm(string term)
    {
        return term
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
    }

    private static bool TryConvertObjectId(object? value, out long objectId)
    {
        switch (value)
        {
            case long longValue:
                objectId = longValue;
                return true;
            case int intValue:
                objectId = intValue;
                return true;
            case JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt64(out var jsonLong):
                objectId = jsonLong;
                return true;
            default:
                objectId = default;
                return false;
        }
    }

    private async Task<ResolvedODataLayer> ResolveODataLayerAsync(
        ODataLayerReadRequest request,
        CancellationToken cancellationToken)
    {
        var (layerId, context, requireCount, requireTextSearch) = request;
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = context is null ? null : TenantScopeHelpers.ResolveRequestTenantId(context);
        var (numbered, matchedByLayerIndex) = SelectODataLayerCandidates(snapshot, layerId, tenantId);
        var number = matchedByLayerIndex
            ? SharedLayerName.SharedBy(snapshot, snapshot.Graph.Publications.Where(layer => layer.LayerIndex == layerId))
            : SharedLayerName.ForStorageNumber(snapshot, layerId);
        var candidates = number.MeantAmong(numbered);
        var (accessible, hasRefusedCandidate) = await CollectAccessibleLayersAsync(new(snapshot, candidates, context), cancellationToken)
            .ConfigureAwait(false);

        // Only layers the caller may read count towards ambiguity, so a hidden layer is never disclosed.
        if (matchedByLayerIndex && accessible.Select(static a => a.Resource.Metadata.Id).Distinct(StringComparer.Ordinal).Skip(1).Any())
        {
            throw new Honua.Core.Exceptions.ResourceConflictException(
                $"Layer index {layerId} is ambiguous across multiple OData services. Use the storage layer id.");
        }

        if (accessible.Count == 0)
        {
            if (hasRefusedCandidate && (!matchedByLayerIndex || candidates.Count == 1))
            {
                throw new Honua.Core.Exceptions.ResourceAccessDeniedException();
            }

            throw new ResourceNotFoundException($"Layer {layerId} not found");
        }

        number.EnsureDecidedFor(accessible.Select(static layer => layer.Publication));
        var selected = SelectPreferred(snapshot, accessible, layerId);
        var reader = await _providerResolver.ResolveQueryReaderAsync(
            snapshot, snapshot.Index.ServicesById[selected.Publication.ServiceId], selected.Resource, selected.Publication, selected.StorageLayerId,
            requireCount, requireTextSearch, cancellationToken).ConfigureAwait(false);
        var publicLayerId = SharedLayerName.PublicNumber(snapshot, selected.Publication, layerId);
        return new ResolvedODataLayer(reader, selected.Publication, selected.Resource, publicLayerId, selected.StorageLayerId);
    }

    private static AccessibleODataLayer SelectPreferred(
        MetadataV2GraphSnapshot snapshot, List<AccessibleODataLayer> accessible, int layerId)
    {
        var (preferred, _, _, _) = LayerValidationHelpers.SelectTripleForLayerId(
            snapshot, accessible.ConvertAll(static layer => layer.Publication), layerId, ServiceProtocols.OData);
        return accessible.First(layer => ReferenceEquals(layer.Publication, preferred));
    }

    private static async Task<(List<AccessibleODataLayer> Accessible, bool HasRefusedCandidate)> CollectAccessibleLayersAsync(
        ODataLayerCandidates request,
        CancellationToken cancellationToken)
    {
        var (snapshot, candidates, context) = request;
        var accessible = new List<AccessibleODataLayer>();
        var hasRefusedCandidate = false;
        foreach (var publication in candidates)
        {
            var (item, refused) = await EvaluateODataCandidateAsync(
                new(snapshot, publication, context), cancellationToken).ConfigureAwait(false);
            hasRefusedCandidate |= refused;
            if (item is not null)
            {
                accessible.Add(item);
            }
        }

        return (accessible, hasRefusedCandidate);
    }

    private readonly record struct ODataCandidateCheck(
        MetadataV2GraphSnapshot Snapshot,
        MetadataV2Layer Publication,
        HttpContext? Context);

    private static async Task<(AccessibleODataLayer? Layer, bool Refused)> EvaluateODataCandidateAsync(
        ODataCandidateCheck candidate,
        CancellationToken cancellationToken)
    {
        var (snapshot, publication, context) = candidate;
        var service = snapshot.Index.ServicesById[publication.ServiceId];
        var resource = snapshot.ResolveResource(publication);
        if (resource is null)
        {
            return (null, false);
        }

        if (context is not null)
        {
            if (!await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, resource, service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false))
            {
                return (null, false);
            }

            if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, resource, cancellationToken).ConfigureAwait(false) is null)
            {
                return (null, true);
            }
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(publication)
            ?? snapshot.ResolveStorageLayerId(resource);
        return (storageLayerId.HasValue ? new AccessibleODataLayer(publication, resource, storageLayerId.Value) : null, false);
    }

    private static (MetadataV2Layer[] Candidates, bool MatchedByLayerIndex) SelectODataLayerCandidates(
        MetadataV2GraphSnapshot snapshot,
        int layerId,
        string? tenantId)
    {
        var visiblePublications = TenantScopeHelpers.FilterVisiblePublications(
                snapshot, snapshot.Graph.Publications, tenantId)
            .Where(p => snapshot.IsRoutable(p) &&
                        snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var svc) &&
                        ODataProtocolConstants.IsEnabled(svc, p))
            .ToArray();

        var candidates = visiblePublications
            .Where(p => snapshot.ResolveStorageLayerId(p) == layerId)
            .ToArray();
        var matchedByLayerIndex = candidates.Length == 0;
        if (matchedByLayerIndex)
        {
            candidates = visiblePublications
                .Where(p => p.LayerIndex == layerId)
                .ToArray();
        }

        return (candidates, matchedByLayerIndex);
    }

    private static string ResolveServiceName(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication)
    {
        return snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
            ? service.Metadata.Name
            : publication.ServiceId;
    }

    private sealed record AccessibleODataLayer(
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        int StorageLayerId);

    private readonly record struct ODataLayerCandidates(
        MetadataV2GraphSnapshot Snapshot,
        List<MetadataV2Layer> Publications,
        HttpContext? Context);

    private sealed record ResolvedODataLayer(
        IFeatureReader Reader,
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        int PublicLayerId,
        int StorageLayerId);

    private sealed record ResolvedRelatedResource(
        MetadataV2Object Resource,
        int PublicLayerId,
        int StorageLayerId)
    {
        public required MetadataV2Layer Publication { get; init; }
    }

    [RequiresPublishedLayerScope]
    public async Task<Dictionary<long, Dictionary<string, object?[]>>> ProcessExpandAsync(
        string expand,
        MetadataV2Object resource,
        int sourceStorageLayerId,
        long[] objectIds,
        CancellationToken cancellationToken)
        => await ProcessExpandAsync(
            expand,
            resource,
            sourceStorageLayerId,
            objectIds,
            context: null,
            cancellationToken)
            .ConfigureAwait(false);

    private sealed record ExpandExecutionInput(
        string Expand,
        MetadataV2Object Resource,
        int SourceStorageLayerId,
        long[] ObjectIds)
    {
        public HttpContext? Context { get; init; }
        public string? Format { get; init; }
    }

    [RequiresPublishedLayerScope]
    public Task<Dictionary<long, Dictionary<string, object?[]>>> ProcessExpandAsync(
        string expand,
        MetadataV2Object resource,
        int sourceStorageLayerId,
        long[] objectIds,
        HttpContext? context,
        CancellationToken cancellationToken = default)
        => ProcessExpandCoreAsync(
            new ExpandExecutionInput(expand, resource, sourceStorageLayerId, objectIds)
            {
                Context = context,
                Format = context is null ? null : ODataRequestValidation.GetQueryValue(context.Request.Query, "$format")
            },
            cancellationToken);

    private async Task<Dictionary<long, Dictionary<string, object?[]>>> ProcessExpandCoreAsync(
        ExpandExecutionInput input,
        CancellationToken cancellationToken)
    {
        var (expand, resource, sourceStorageLayerId, objectIds) = input;
        var context = input.Context;
        var format = input.Format;
        ArgumentNullException.ThrowIfNull(resource);
        var visibleResource = context is not null
            ? await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false)
            : resource;

        var result = new Dictionary<long, Dictionary<string, object?[]>>();
        var requestedIds = objectIds.ToHashSet();
        var remainingRows = _maxExpandedRows;

        // Parse $expand expression and honor supported expand options, e.g. Rel($select=Name).
        var relationshipOptions = ParseExpandRelationshipOptions(expand);
        EnsureExpandTargetsExist(relationshipOptions, visibleResource);
        if (objectIds.Length == 0)
        {
            return result;
        }

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        // Find matching relationships
        foreach (var relationship in visibleResource.Relationships)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sanitizedName = ODataUtilityService.SanitizeIdentifier(relationship.Name);
            var metadataName = ODataUtilityService.BuildRelationshipMetadataNameForV2(
                relationship.Name,
                relationship.Id);
            if (FindExpandRelationshipOptions(relationshipOptions, (relationship.Name, sanitizedName, metadataName)) is not { } expandOptions)
            {
                continue;
            }

            var outputName = expandOptions.Name;

            // A declared/expanded navigation property must always appear in the payload
            // (as an empty collection) even when the related resource is unavailable,
            // otherwise the expansion is silently dropped from the response.
            foreach (var objectId in objectIds)
            {
                if (!result.TryGetValue(objectId, out var relationsDict))
                {
                    relationsDict = new Dictionary<string, object?[]>();
                    result[objectId] = relationsDict;
                }

                relationsDict.TryAdd(outputName, Array.Empty<object?>());
            }

            var related = await ResolveRelatedResourceAsync(
                    new RelatedResourceLookup(snapshot, relationship),
                    context,
                    cancellationToken)
                .ConfigureAwait(false);
            if (related is null)
            {
                continue;
            }

            var relatedHiddenFields = ValidateRelatedSelectFields(related.Resource, expandOptions.SelectFields);
            var relatedAxisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
                _crsRegistry,
                related.Resource.ReadSrid() ?? 4326,
                cancellationToken);

            var relatedQuery = RelatedQuery.ForObjects(
                objectIds,
                related.StorageLayerId,
                relationship.OriginField,
                relationship.DestinationField) with
            {
                Limit = checked(remainingRows + 1),
                RelatedPublication = related.Publication
            };
            var relatedResult = await _relationshipStore.QueryRelatedAsync(
                sourceStorageLayerId,
                relatedQuery,
                cancellationToken);

            if (relatedResult.Items.Length > remainingRows)
            {
                throw new ArgumentException(
                    $"The $expand result exceeds the OData:MaxPageSize related-row budget ({_maxExpandedRows}). Narrow the parent query or request related features separately.");
            }

            remainingRows -= relatedResult.Items.Length;
            var childGroups = GroupRelatedFeatures(
                relatedResult.Items,
                new RelatedFeatureGroupContext
                {
                    Related = related,
                    Relationship = relationship,
                    ExpandOptions = expandOptions,
                    RequestedIds = requestedIds,
                    AxisOrder = relatedAxisOrder,
                    HiddenFields = relatedHiddenFields,
                    PropertyTypes = context is null || ODataUtilityService.ShouldIncludeContext(context.Request, format)
                        ? ODataDynamicPropertyTypes.From(related.Resource)
                        : ODataDynamicPropertyTypes.None
                },
                cancellationToken);

            foreach (var (originId, children) in childGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result[originId][outputName] = children.ToArray();
            }
        }

        return result;
    }

    private static long[] ReadLegacyOriginIds(Feature feature, string destinationField)
    {
        feature.Attributes.TryGetValue(destinationField, out var value);
        return value switch
        {
            long id => [id],
            int id => [id],
            string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) => [id],
            JsonElement element when element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var id) => [id],
            _ => []
        };
    }

    internal sealed record ExpandRelationshipOptions(string Name, HashSet<string>? SelectFields);

    // Skipping an unknown name would leave @odata.context claiming an expansion that is absent.
    private static void EnsureExpandTargetsExist(
        IReadOnlyDictionary<string, ExpandRelationshipOptions> optionsByName,
        MetadataV2Object resource)
    {
        var known = resource.Relationships
            .SelectMany(relationship => new[]
            {
                relationship.Name,
                ODataUtilityService.SanitizeIdentifier(relationship.Name),
                ODataUtilityService.BuildRelationshipMetadataNameForV2(relationship.Name, relationship.Id),
            })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = optionsByName.Keys.FirstOrDefault(name => name != "*" && !known.Contains(name));
        if (unknown != null)
        {
            throw new ArgumentException($"Unknown navigation property '{unknown}' in $expand.");
        }
    }

    internal static Dictionary<string, ExpandRelationshipOptions> ParseExpandRelationshipOptions(string expand)
    {
        var optionsByName = new Dictionary<string, ExpandRelationshipOptions>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(expand))
        {
            return optionsByName;
        }

        var segments = ODataContextSelection.SplitTopLevel(expand);
        for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
        {
            var trimmed = segments[segmentIndex].Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            var optionIndex = trimmed.IndexOf('(');
            var namePart = optionIndex >= 0 ? trimmed[..optionIndex] : trimmed;
            if (namePart.Contains('/', StringComparison.Ordinal))
            {
                throw new ArgumentException("Nested $expand paths are not supported.");
            }

            HashSet<string>? selectFields = null;
            if (optionIndex >= 0)
            {
                if (!trimmed.EndsWith(')'))
                {
                    throw new ArgumentException("Invalid $expand option syntax.");
                }

                var optionText = trimmed[(optionIndex + 1)..^1];
                selectFields = ParseExpandSelectFields(optionText);
                trimmed = trimmed[..optionIndex];
            }

            trimmed = trimmed.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                optionsByName[trimmed] = new ExpandRelationshipOptions(trimmed, selectFields);
            }
        }

        return optionsByName;
    }

    private static HashSet<string>? ParseExpandSelectFields(string optionText)
    {
        HashSet<string>? selectFields = null;
        foreach (var option in optionText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = option.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                throw new ArgumentException($"Invalid option '{option}' inside $expand.");
            }

            var key = option[..separator].Trim();
            if (key.Equals("$expand", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Nested $expand paths are not supported.");
            }

            if (!key.Equals("$select", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Option '{key}' is not supported inside $expand.");
            }

            var value = option[(separator + 1)..];
            selectFields = value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(field => !string.IsNullOrWhiteSpace(field))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return selectFields is { Count: > 0 } && !selectFields.Contains("*")
            ? selectFields
            : null;
    }

    private static ExpandRelationshipOptions? FindExpandRelationshipOptions(
        Dictionary<string, ExpandRelationshipOptions> optionsByName,
        (string RelationshipName, string SanitizedName, string MetadataName) names)
    {
        if (optionsByName.TryGetValue(names.RelationshipName, out var relationshipOptions))
        {
            return relationshipOptions;
        }

        if (optionsByName.TryGetValue(names.SanitizedName, out var sanitizedOptions))
        {
            return sanitizedOptions;
        }

        if (optionsByName.TryGetValue(names.MetadataName, out var metadataOptions))
        {
            return metadataOptions;
        }

        return optionsByName.TryGetValue("*", out var wildcardOptions)
            ? wildcardOptions with { Name = names.RelationshipName }
            : null;
    }

    internal static string? ResolveEffectiveExpandForContext(string? expand, MetadataV2Object resource)
    {
        if (string.IsNullOrWhiteSpace(expand))
        {
            return expand;
        }

        var expandedSegments = new List<string>();
        foreach (var raw in ODataContextSelection.SplitTopLevel(expand))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var optionIndex = trimmed.IndexOf('(');
            var name = optionIndex < 0 ? trimmed : trimmed[..optionIndex].Trim();
            var suffix = optionIndex < 0 ? string.Empty : trimmed[optionIndex..];
            if (!name.Equals("*", StringComparison.Ordinal))
            {
                expandedSegments.Add(trimmed);
                continue;
            }

            foreach (var relationship in resource.Relationships)
            {
                expandedSegments.Add($"{relationship.Name}{suffix}");
            }
        }

        return expandedSegments.Count == 0 ? null : string.Join(",", expandedSegments);
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 3014, Level = LogLevel.Error, Message = "OData $search failed for layer {LayerId}.")]
        public static partial void SearchFailed(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(EventId = 3012, Level = LogLevel.Warning, Message = "Invalid OData $apply expression for layer {LayerId}.")]
        public static partial void InvalidApplyExpression(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(EventId = 3013, Level = LogLevel.Error, Message = "OData $apply aggregation failed for layer {LayerId}.")]
        public static partial void ApplyFailed(ILogger logger, int layerId, Exception exception);
    }
}
