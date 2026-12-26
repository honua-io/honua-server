// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    public async Task<ODataSearchResult> HandleSearchAsync(
        int layerId,
        string searchExpression,
        string baseUrl,
        int? top = null,
        int? skip = null,
        bool? count = null,
        string? filter = null,
        string? orderby = null,
        string? select = null,
        string? expand = null,
        CancellationToken cancellationToken = default)
        => await HandleSearchAsync(
            layerId,
            searchExpression,
            baseUrl,
            top,
            skip,
            count,
            filter,
            orderby,
            select,
            expand,
            context: null,
            cancellationToken)
            .ConfigureAwait(false);

    public async Task<ODataSearchResult> HandleSearchAsync(
        int layerId,
        string searchExpression,
        string baseUrl,
        int? top = null,
        int? skip = null,
        bool? count = null,
        string? filter = null,
        string? orderby = null,
        string? select = null,
        string? expand = null,
        HttpContext? context = null,
        CancellationToken cancellationToken = default,
        BoundingBox? bbox = null)
    {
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

        // Convert features to OData format
        var featuresData = result.Items.Select(feature =>
        {
            var dict = new Dictionary<string, object?>
            {
                ["ObjectId"] = feature.Id,
                ["LayerId"] = resolvedLayer.PublicLayerId,
                ["Geometry"] = ODataGeometryConverter.ConvertWkbToGeometry(
                    _geometryService,
                    feature.Geometry,
                    srid,
                    axisOrder)
            };

            var attributes = ODataAttributeSerializer.Serialize(feature.Attributes);
            foreach (var (key, value) in attributes)
            {
                if (ODataUtilityService.IsReservedFeatureProperty(key) || hiddenFields.Contains(key))
                {
                    continue;
                }

                dict[key] = value;
            }

            return dict;
        }).ToArray();

        if (!string.IsNullOrWhiteSpace(expand))
        {
            var objectIds = result.Items.Select(feature => feature.Id).ToArray();
            var expanded = await ProcessExpandAsync(
                expand,
                resource,
                resolvedLayer.StorageLayerId,
                objectIds,
                context,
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
                search: searchExpression);
        }

        return new ODataSearchResult
        {
            Context = ODataUtilityService.BuildContextUrl(baseUrl, "Features", select: select, expand: expand),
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

        // Use existing aggregation handler for processing
        var reader = resolvedLayer.Reader;
        var stream = ReferenceEquals(reader, _featureReader)
            ? _streamingFeatureStore
            : reader as IStreamingFeatureStore;
        var handler = new ODataAggregationHandler(reader, stream, _queryService, _maxApplyInputRows);
        var result = await handler.ProcessAggregationAsync(
            resolvedLayer.StorageLayerId,
            resource,
            applyExpression,
            filter,
            baseUrl,
            resolvedLayer.PublicLayerId,
            cancellationToken,
            request.Bbox);
        return ODataApplyResultShaper.Shape(
            result,
            new(aggregation, ODataDecimalText.FieldsOf(resource)),
            request.ResultOptions,
            request.ResultOptions?.Filter is { Length: > 0 } ? _queryService.ApplyBasicFilter : null);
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

    internal static List<List<(string term, bool isNegated, bool isPhrase)>> ParseSearchExpression(string search)
    {
        var tokens = SearchTokenRegex().Matches(search).Select(static match => match.Value).ToArray();
        if (tokens.Length == 0)
        {
            return [];
        }

        var parser = new SearchExpressionParser(tokens);
        var expression = parser.ParseOr();
        if (!parser.AtEnd)
        {
            throw new ArgumentException("Invalid $search expression: unexpected closing parenthesis.");
        }

        return ExpandSearchDnf(expression);
    }

    private abstract record SearchNode;
    private sealed record SearchTermNode(string Term, bool IsNegated, bool IsPhrase) : SearchNode;
    private sealed record SearchAndNode(SearchNode Left, SearchNode Right) : SearchNode;
    private sealed record SearchOrNode(SearchNode Left, SearchNode Right) : SearchNode;

    private sealed class SearchExpressionParser(string[] tokens)
    {
        private int _index;
        public bool AtEnd => _index >= tokens.Length;

        public SearchNode ParseOr()
        {
            var left = ParseAnd();
            while (MatchKeyword("OR"))
            {
                left = new SearchOrNode(left, ParseAnd());
            }

            return left;
        }

        private SearchNode ParseAnd()
        {
            var left = ParseUnary();
            while (!AtEnd && !Peek(")") && !PeekKeyword("OR"))
            {
                MatchKeyword("AND");
                left = new SearchAndNode(left, ParseUnary());
            }

            return left;
        }

        private SearchNode ParseUnary()
            => MatchKeyword("NOT")
                ? NegateNode(ParseUnary())
                : ParsePrimary();

        private SearchNode ParsePrimary()
        {
            if (AtEnd)
            {
                throw new ArgumentException("Invalid $search expression: expected search term.");
            }

            var token = tokens[_index++];
            if (token == "(")
            {
                var inner = ParseOr();
                if (!Match(")"))
                {
                    throw new ArgumentException("Invalid $search expression: missing closing parenthesis.");
                }

                return inner;
            }

            if (token == ")" || token.Equals("AND", StringComparison.OrdinalIgnoreCase) || token.Equals("OR", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Invalid $search expression: unexpected token '{token}'.");
            }

            var isPhrase = token.Length >= 2 && token.StartsWith('"') && token.EndsWith('"');
            var term = isPhrase ? token[1..^1] : token;
            if (string.IsNullOrWhiteSpace(term) || term.Length > MaxSearchTermLength)
            {
                throw new ArgumentException(
                    $"$search term must be non-empty and at most {MaxSearchTermLength} characters.");
            }

            return new SearchTermNode(term, false, isPhrase);
        }

        private bool MatchKeyword(string keyword)
        {
            if (!PeekKeyword(keyword))
            {
                return false;
            }

            _index++;
            return true;
        }

        private bool Match(string literal)
        {
            if (!Peek(literal))
            {
                return false;
            }

            _index++;
            return true;
        }

        private bool PeekKeyword(string keyword) => !AtEnd && tokens[_index].Equals(keyword, StringComparison.OrdinalIgnoreCase);
        private bool Peek(string literal) => !AtEnd && tokens[_index] == literal;
    }

    private static SearchNode NegateNode(SearchNode node) => node switch
    {
        SearchTermNode term => term with { IsNegated = !term.IsNegated },
        SearchAndNode and => new SearchOrNode(NegateNode(and.Left), NegateNode(and.Right)),
        SearchOrNode or => new SearchAndNode(NegateNode(or.Left), NegateNode(or.Right)),
        _ => throw new ArgumentException("Invalid $search expression.")
    };

    private static List<List<(string term, bool isNegated, bool isPhrase)>> ExpandSearchDnf(SearchNode node)
    {
        const int maxDnfClauses = 64;
        return node switch
        {
            SearchTermNode term => [[(term.Term, term.IsNegated, term.IsPhrase)]],
            SearchOrNode or => CombineOr(ExpandSearchDnf(or.Left), ExpandSearchDnf(or.Right), maxDnfClauses),
            SearchAndNode and => CombineAnd(ExpandSearchDnf(and.Left), ExpandSearchDnf(and.Right), maxDnfClauses),
            _ => []
        };
    }

    private static List<List<(string term, bool isNegated, bool isPhrase)>> CombineOr(
        List<List<(string term, bool isNegated, bool isPhrase)>> left,
        List<List<(string term, bool isNegated, bool isPhrase)>> right,
        int maxClauses)
    {
        if (left.Count + right.Count > maxClauses)
        {
            throw new ArgumentException("$search expression expands to too many clauses.");
        }

        var combined = new List<List<(string term, bool isNegated, bool isPhrase)>>(left.Count + right.Count);
        combined.AddRange(left);
        combined.AddRange(right);
        return combined;
    }

    private static List<List<(string term, bool isNegated, bool isPhrase)>> CombineAnd(
        List<List<(string term, bool isNegated, bool isPhrase)>> left,
        List<List<(string term, bool isNegated, bool isPhrase)>> right,
        int maxClauses)
    {
        if (left.Count * right.Count > maxClauses)
        {
            throw new ArgumentException("$search expression expands to too many clauses.");
        }

        var combined = new List<List<(string term, bool isNegated, bool isPhrase)>>(left.Count * right.Count);
        foreach (var l in left)
        {
            foreach (var r in right)
            {
                var clause = new List<(string term, bool isNegated, bool isPhrase)>(l.Count + r.Count);
                clause.AddRange(l);
                clause.AddRange(r);
                combined.Add(clause);
            }
        }

        return combined;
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

    [RequiresPublishedLayerScope]
    public async Task<Dictionary<long, Dictionary<string, object?[]>>> ProcessExpandAsync(
        string expand,
        MetadataV2Object resource,
        int sourceStorageLayerId,
        long[] objectIds,
        HttpContext? context,
        CancellationToken cancellationToken = default)
    {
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
            if (!TryGetExpandRelationshipOptions(
                    relationshipOptions,
                    relationship.Name,
                    sanitizedName,
                    metadataName,
                    out var expandOptions))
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
                    HiddenFields = relatedHiddenFields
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

    private static bool TryGetExpandRelationshipOptions(
        IReadOnlyDictionary<string, ExpandRelationshipOptions> optionsByName,
        string relationshipName,
        string sanitizedName,
        string metadataName,
        out ExpandRelationshipOptions options)
    {
        if (optionsByName.TryGetValue(relationshipName, out var relationshipOptions))
        {
            options = relationshipOptions;
            return true;
        }

        if (optionsByName.TryGetValue(sanitizedName, out var sanitizedOptions))
        {
            options = sanitizedOptions;
            return true;
        }

        if (optionsByName.TryGetValue(metadataName, out var metadataOptions))
        {
            options = metadataOptions;
            return true;
        }

        options = null!;
        return false;
    }

    [GeneratedRegex(@"""[^""]+""|\(|\)|[^\s()""]+", RegexOptions.CultureInvariant)]
    private static partial Regex SearchTokenRegex();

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
