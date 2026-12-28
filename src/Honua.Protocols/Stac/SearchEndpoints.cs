// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Federation.Services;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Query;
using Honua.Core.Features.Validation;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Stac;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Stac.Models;
using Honua.Protocols.Stac.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

using Honua.Core.Abstractions.Features.Rasters.Abstractions;

namespace Honua.Protocols.Stac;

internal static partial class SearchEndpoints
{
    private const int Wgs84Srid = 4326;
    internal const int MaxSearchCollections = 100;
    private const int MaxItemIdCount = 512;
    private delegate bool TryParseDelegate<TValue>(string input, out TValue value);

    public static IEndpointRouteBuilder MapStacSearchEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/stac/search", HandleSearchGet)
            .WithDisplayName("STAC Search (GET)")
            .WithName("StacSearchGet")
            .WithSummary("Search STAC items via GET")
            .WithDescription("Searches STAC items across collections with spatial, temporal, and property filters")
            .WithTags("STAC")
            .Produces<StacItemCollection>(200, MediaTypes.GeoJson)
            .Produces(400)
            .Produces(403)
            .Produces(409);

        // Read-only OGC/STAC search surface; anonymous by design. The POST form
        // mirrors the GET search semantics — the body just carries the same
        // filter parameters as a JSON document — and is gated downstream by the
        // per-publication access policy via StacV2Lookups.ResolveVisibleStacPublicationsAsync.
        endpoints.MapPost("/stac/search", HandleSearchPost)
            .WithMetadata(ReadOnlyRequestMetadata.Instance)
            .WithDisplayName("STAC Search (POST)")
            .WithName("StacSearchPost")
            .WithSummary("Search STAC items via POST")
            .WithDescription("Searches STAC items across collections with a JSON request body")
            .WithTags("STAC")
            .Accepts<StacSearchRequest>(MediaTypes.Json)
            .AllowAnonymous()
            .Produces<StacItemCollection>(200, MediaTypes.GeoJson)
            .Produces(400)
            .Produces(403)
            .Produces(409);

        return endpoints;
    }

    private static async Task<IResult> HandleSearchGet(
        HttpContext context,
        [FromQuery(Name = "limit")] string? limitText,
        [FromQuery(Name = "offset")] string? offsetText,
        [FromQuery] string? token,
        [FromQuery(Name = "next")] string? next,
        [FromQuery] string? bbox,
        [FromQuery] string? datetime,
        [FromQuery] string? collections,
        [FromQuery] string? ids,
        [FromQuery] string? intersects,
        [FromQuery] string? fields,
        [FromQuery] string? sortby,
        [FromQuery(Name = "filter")] string? filter,
        [FromQuery(Name = "filter-lang")] string? filterLang,
        [FromQuery(Name = "filter-crs")] string? filterCrs,
        [FromServices] StacSearchDependencies deps)
    {
        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.SearchGet,
            "/stac/search",
            HttpMethods.Get);

        if (StacQueryValidation.Validate(
            context, OgcCommonUtilities.ValidateQueryParameters(context.Request, StacConstants.AllowedQueryParameters.SearchGet)) is { } validationError)
        {
            StacTelemetry.SetFailed(activity, "invalid_query_parameters");
            return validationError;
        }

        var (limit, offset, pagingError) = StacPagingParameters.Parse(limitText, offsetText);
        if (pagingError is not null)
        {
            StacTelemetry.SetFailed(activity, "invalid_paging_parameters");
            return StandardErrorHelpers.CreateBadRequest(context, pagingError);
        }

        if (!TryBuildSearchRequestFromGet(
                limit,
                datetime,
                bbox,
                collections,
                ids,
                intersects,
                fields,
                sortby,
                filter,
                filterLang,
                filterCrs,
                true,
                out var request,
                out var requestError))
        {
            StacTelemetry.SetFailed(activity, "invalid_search_parameters");
            return StandardErrorHelpers.CreateBadRequest(context, requestError ?? "Invalid search parameters.");
        }

        // GET pages with "next=offset:N". A query "token" is a GSR portal
        // credential unless it is exactly that cursor, in which case it is still
        // accepted. Any other token value is ignored here so it can authenticate.
        int effectiveOffset;
        if (next is not null)
        {
            if (!StacContinuationTokens.TryParse(next, out effectiveOffset))
            {
                StacTelemetry.SetFailed(activity, "invalid_pagination_token");
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid pagination token.");
            }
        }
        else if (!StacContinuationTokens.TryParse(token, out effectiveOffset))
        {
            effectiveOffset = offset ?? 0;
        }

        return await ExecuteSearchAsync(
            request,
            effectiveOffset,
            context,
            deps.FeatureReader,
            deps.GeometryService,
            deps.FilterProcessor,
            defaultFilterLangIsText: true,
            deps.Logger,
            cogArtifactLocator: deps.CogArtifactLocator);
    }

    private static async Task<IResult> HandleSearchPost(
        HttpContext context,
        [FromServices] StacSearchDependencies deps)
    {
        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.SearchPost,
            "/stac/search",
            HttpMethods.Post);

        var (request, bodyError) = await ReadSearchBodyAsync(context).ConfigureAwait(false);
        if (request is null)
        {
            StacTelemetry.SetFailed(activity, "invalid_search_body");
            return bodyError!;
        }

        if (!TryParseContinuationToken(request.Token, out var postOffset))
        {
            StacTelemetry.SetFailed(activity, "invalid_pagination_token");
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid pagination token.");
        }

        return await ExecuteSearchAsync(
            request,
            postOffset,
            context,
            deps.FeatureReader,
            deps.GeometryService,
            deps.FilterProcessor,
            defaultFilterLangIsText: false,
            deps.Logger,
            isPostSearch: true,
            cogArtifactLocator: deps.CogArtifactLocator);
    }

    private static async Task<IResult> ExecuteSearchAsync(
        StacSearchRequest request,
        int offset,
        HttpContext context,
        IFeatureReader featureReader,
        IGeometryService geometryService,
        Cql2FilterProcessor filterProcessor,
        bool defaultFilterLangIsText,
        ILogger logger,
        bool isPostSearch = false,
        ICogArtifactLocator? cogArtifactLocator = null)
    {
        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.SearchExecute,
            "/stac/search",
            context.Request.Method);

        if (!TryRequireTenantContext(context, activity, out var tenantError))
        {
            return tenantError!;
        }

        if (request.Limit is < 1)
        {
            StacTelemetry.SetFailed(activity, "invalid_limit");
            return StandardErrorHelpers.CreateBadRequest(context, "limit must be greater than or equal to 1.");
        }

        // STAC Item Search: supplying both bbox and intersects is invalid regardless of which
        // collections resolve.  Check up front so an empty-target search still returns 400.
        if (request.Bbox is { IsDefault: false } && request.Intersects.HasValue)
        {
            StacTelemetry.SetFailed(activity, "bbox_and_intersects");
            return StandardErrorHelpers.CreateBadRequest(
                context, "Only one of bbox or intersects may be specified.");
        }

        // Validate datetime syntax once up front, independently of per-resource temporal field
        // resolution.  ParseDatetime returns null both for invalid syntax AND when the resource has
        // no temporal field; IsValidDatetimeSyntax separates those two cases so a bad value is
        // rejected here (400) while a collection that has no temporal field is simply not filtered
        // (STAC Item Search spec: datetime is a filter, not a hard requirement on the collection).
        if (!string.IsNullOrWhiteSpace(request.Datetime) &&
            !StacFilterHelpers.IsValidDatetimeSyntax(request.Datetime))
        {
            StacTelemetry.SetFailed(activity, "invalid_datetime");
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid datetime parameter.");
        }

        if (request.Sortby is { IsDefault: false, Length: > RequestedSort.MaxTerms })
        {
            StacTelemetry.SetFailed(activity, "too_many_sort_terms");
            return StandardErrorHelpers.CreateBadRequest(context, RequestedSort.TooManyTermsMessage("sortby"));
        }

        if (request.Collections is { IsDefault: false, Length: > MaxSearchCollections })
        {
            StacTelemetry.SetFailed(activity, "too_many_collections");
            return StandardErrorHelpers.CreateBadRequest(
                context, $"collections supports at most {MaxSearchCollections} entries.");
        }

        var effectiveLimit = Math.Clamp(
            request.Limit ?? StacConstants.DefaultSearchLimit,
            1,
            StacConstants.ResolveMaxSearchLimit(context));

        var collectionCount = request.Collections is { IsDefault: false } c ? c.Length : 0;
        StacLog.SearchRequested(logger, collectionCount, effectiveLimit);

        try
        {
            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var baseUrl = BaseUrlResolver.GetBaseUrl(context);

            // Resolve target publications with STAC protocol gating + access policy
            // off the V2 metadata graph, then hide any caller-masked fields.
            var visible = await WithCallerSchemasAsync(
                context,
                await StacV2Lookups.ResolveVisibleStacPublicationsAsync(
                    context, cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            IEnumerable<StacV2Lookups.ResolvedStacPublication> matchedPublications =
                visible.Where(static item => item.Publication.IsAdvertised());
            if (request.Collections is { IsDefault: false } requestedCollections && requestedCollections.Length > 0)
            {
                // Match requested collection IDs against all visible STAC publications before
                // storage-layer deduplication so an alias on a secondary publication is not dropped
                // and unadvertised collections stay directly requestable by name.
                var selection = SelectRequestedCollections(visible, requestedCollections);
                if (selection.AmbiguityError is not null)
                {
                    StacTelemetry.SetFailed(activity, "ambiguous_collection");
                    return StandardErrorHelpers.CreateConflict(context, selection.AmbiguityError);
                }

                matchedPublications = selection.Targets;
            }

            // Multiple STAC-enabled publications can resolve to the same storage layer
            // (e.g. one resource published through two services). Deduplicate those that show the
            // same rows by storage layer (or resource id when unbound) rather than per-service
            // LayerIndex so distinct services that both publish layer 0 are both searchable.
            IEnumerable<StacV2Lookups.ResolvedStacPublication> targets = matchedPublications
                .GroupBy(static t => (t.StorageLayerId, LayerReadSecurityTarget.ViewOf(t.Snapshot, t.Resource, t.Publication)))
                .Select(g => g.First())
                .ToArray();

            if (request.Ids is { IsDefault: false } requestedIds && requestedIds.Length > 0)
            {
                if (!TryNormalizeIdTokenSet(requestedIds, out var normalizedIds, out var idsError))
                {
                    StacTelemetry.SetFailed(activity, "invalid_ids");
                    return StandardErrorHelpers.CreateBadRequest(context, idsError ?? "Invalid ids parameter.");
                }

                var targetList = targets.ToArray();
                StacTelemetry.SetSearchTags(activity, effectiveLimit, offset, collectionCount, targetList.Length);
                return await ExecuteSearchAcrossPublicationsAsync(
                    request,
                    offset,
                    context,
                    baseUrl,
                    featureReader,
                    geometryService,
                    filterProcessor,
                    defaultFilterLangIsText,
                    logger,
                    targetList,
                    normalizedIds,
                    effectiveLimit,
                    isPostSearch,
                    cogArtifactLocator);
            }

            var allTargets = targets.ToArray();
            StacTelemetry.SetSearchTags(activity, effectiveLimit, offset, collectionCount, allTargets.Length);
            return await ExecuteSearchAcrossPublicationsAsync(
                request,
                offset,
                context,
                baseUrl,
                featureReader,
                geometryService,
                filterProcessor,
                defaultFilterLangIsText,
                logger,
                allTargets,
                null,
                effectiveLimit,
                isPostSearch,
                cogArtifactLocator);
        }
        catch (UnevaluableLikePatternException)
        {
            StacTelemetry.SetFailed(activity, "unevaluable_like_pattern");
            return StandardErrorHelpers.CreateBadRequest(context, "LIKE pattern could not be evaluated.");
        }
        catch (OperationCanceledException ex)
            when (TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            StacTelemetry.RecordException(activity, ex);
            throw;
        }
        // Endpoint boundary: catch-all is intentional here, telemetry-recorded and logged below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StacTelemetry.RecordException(activity, ex);
            StacLog.OperationFailed(logger, ex);
            return StandardErrorHelpers.CreateQueryFailure(
                context, ex, "An error occurred during STAC search.");
        }
    }

    private static async Task<StacV2Lookups.ResolvedStacPublication[]> WithCallerSchemasAsync(
        HttpContext context,
        StacV2Lookups.ResolvedStacPublication[] entries,
        CancellationToken cancellationToken)
    {
        var callerEntries = new List<StacV2Lookups.ResolvedStacPublication>(entries.Length);
        foreach (var entry in entries)
        {
            if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, entry.Resource, cancellationToken).ConfigureAwait(false) is { } callerResource)
            {
                callerEntries.Add(entry with { Resource = callerResource });
            }
        }

        return [.. callerEntries];
    }

    private static async Task<IResult> ExecuteSearchAcrossPublicationsAsync(
        StacSearchRequest request,
        int offset,
        HttpContext context,
        string baseUrl,
        IFeatureReader featureReader,
        IGeometryService geometryService,
        Cql2FilterProcessor filterProcessor,
        bool defaultFilterLangIsText,
        ILogger logger,
        StacV2Lookups.ResolvedStacPublication[] targets,
        ImmutableArray<string>? requestedItemIds,
        int effectiveLimit,
        bool isPostSearch,
        ICogArtifactLocator? cogArtifactLocator = null)
    {
        // Search spans collections and a page can revisit a layer many times, while
        // each lookup confirms the artifact against storage. Resolve once per layer
        // and reuse. Pre-resolved because the projections below are synchronous
        // Select lambdas that cannot await.
        var cogByLayer = new Dictionary<int, CogArtifactReference?>();

        async ValueTask<CogArtifactReference?> CogForLayerAsync(int layer, CancellationToken ct)
        {
            if (cogArtifactLocator is null)
            {
                return null;
            }

            if (cogByLayer.TryGetValue(layer, out var cached))
            {
                return cached;
            }

            var resolved = await cogArtifactLocator
                .TryResolveAsync(layer, ct)
                .ConfigureAwait(false);
            cogByLayer[layer] = resolved;
            return resolved;
        }

        StacItem ProjectCandidate(GlobalSearchCandidate candidate)
            => ApplyFieldProjection(
                StacMappingService.MapFeatureToItem(
                    candidate.Feature,
                    candidate.Target.Resource,
                    candidate.Target.Publication,
                    candidate.Target.CollectionId,
                    baseUrl,
                    candidate.Projection?.SelectedProperties,
                    geometrySrid: Wgs84Srid,
                    cogArtifact: cogByLayer.TryGetValue(candidate.Target.CollectionNumber, out var artifact) ? artifact : null),
                candidate.Projection);

        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.SearchWork,
            "/stac/search",
            context.Request.Method);
        StacTelemetry.SetSearchTags(
            activity,
            effectiveLimit,
            offset,
            request.Collections is { IsDefault: false } collections ? collections.Length : 0,
            targets.Length);

        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        StacV2Lookups.ResolvedStacPublication? readingTarget = null;
        try
        {
            var allItems = ImmutableArray.CreateBuilder<StacItem>();
            var globallyOrderedCandidates = requestedItemIds is { Length: > 0 } &&
                request.Sortby is { IsDefault: false, Length: > 0 }
                    ? new List<GlobalSearchCandidate>()
                    : null;
            // sortby across more than one collection is a global order. Each target
            // contributes its own ordered prefix; the prefixes are merged below.
            var crossCollectionOrdered = globallyOrderedCandidates is null &&
                targets.Length > 1 &&
                request.Sortby is { IsDefault: false, Length: > 0 }
                    ? new List<GlobalSearchCandidate>()
                    : null;
            long totalMatched = 0;
            var omitCount = context.RequestServices.GetRequiredService<IOptions<StacOptions>>().Value.NumberMatchedPolicy
                == StacNumberMatchedPolicy.OmitWhenExpensive;
            var pageLimit = omitCount ? effectiveLimit + 1 : effectiveLimit;
            var remainingSkip = offset;
            // A cross-collection sort reads each collection's ordered prefix up to
            // offset + limit and merges them in memory, so the window must stay
            // bounded: an unbounded offset would load every row of every collection.
            var crossCollectionWindow = 0;
            if (crossCollectionOrdered is not null)
            {
                if (!TryGetCrossCollectionWindow(offset, effectiveLimit, pageLimit, out crossCollectionWindow))
                {
                    StacTelemetry.SetFailed(activity, "cross_collection_sort_window_limit");
                    return StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"sortby across multiple collections supports at most {StacConstants.MaxSearchLimit} items " +
                        "(offset + limit). Narrow collections to a single collection to page further.");
                }
            }

            if (ValidateSearchOffsetLimits(context, new SearchOffsetCheck { Offset = offset, TargetCount = targets.Length, OmitCount = omitCount }, activity) is { } offsetError)
            {
                return offsetError;
            }

            var hasEmptyIdFilter = requestedItemIds is { Length: 0 };
            // STAC item search is a union across the selected collections. A property
            // absent from one selected collection is evaluated as NULL for that
            // collection, preserving SQL AND/OR/NOT semantics. Rejecting the whole search
            // was a real interop failure: an unscoped `client.search(filter=...)` on any
            // collection-specific property (or on `datetime`, which /stac/queryables
            // advertises catalog-wide) returned 400. The error is
            // retained and still returned when no selected collection declares the
            // property, so a typo is never silently answered with an empty result set.
            string? inapplicableFilterError = null;
            var appliedToAnyCollection = false;
            IReadOnlyList<MetadataV2Object>? crossCollectionResources = targets.Length > 1
                ? targets.Select(target => target.Resource).ToArray()
                : null;
            foreach (var target in targets)
            {
                readingTarget = target;
                if (hasEmptyIdFilter)
                {
                    break;
                }

                var isStorageBound = !string.IsNullOrEmpty(target.Publication.StorageBindingId);
                var layerQueryResult = await TryBuildLayerQuery(
                    request,
                    target.Resource,
                    requestedItemIds,
                    geometryService,
                    filterProcessor,
                    defaultFilterLangIsText,
                    target.CollectionId,
                    isStorageBound,
                    crossCollectionResources,
                    cancellationToken);
                if (!layerQueryResult.IsSuccess)
                {
                    if (layerQueryResult.IsCollectionInapplicable && targets.Length > 1)
                    {
                        inapplicableFilterError ??= layerQueryResult.Error;
                        continue;
                    }

                    StacTelemetry.SetFailed(activity, "invalid_search_parameters");
                    return StandardErrorHelpers.CreateBadRequest(context, layerQueryResult.Error ?? "Invalid search parameters.");
                }

                appliedToAnyCollection = true;

                // Validate the other query parameters before excluding an undated collection.
                // A display fallback is not an acquisition time and cannot supply a match.
                if (!string.IsNullOrWhiteSpace(request.Datetime) && layerQueryResult.Query.TemporalFilter is null)
                {
                    continue;
                }

                var query = layerQueryResult.Query;
                var projection = layerQueryResult.Projection;
                var layerId = target.LayerIndex;
                var collectionNumber = target.CollectionNumber;
                var collectionId = target.CollectionId;
                var resolvedOrder = query.OrderBy is { IsDefaultOrEmpty: false } orderBy
                    ? orderBy
                    : ImmutableArray<OrderByClause>.Empty;
                if (await StacFeatureReaderResolver.ResolveAsync(
                        context,
                        featureReader,
                        target.Snapshot,
                        target.Service,
                        target.Resource,
                        target.Publication,
                        cancellationToken).ConfigureAwait(false) is not { } readerResolution)
                {
                    continue;
                }

                var targetReader = readerResolution.Reader;
                var storageLayerId = readerResolution.StorageLayerId;
                using var definitionFilterScope = LayerDefinitionFilterScope.Push(target.Publication);

                async Task AddMatchesToPageAsync(ImmutableArray<Feature> matchedFeatures)
                {
                    totalMatched += matchedFeatures.Length;

                    if (remainingSkip >= matchedFeatures.Length)
                    {
                        remainingSkip -= matchedFeatures.Length;
                        return;
                    }

                    var remaining = pageLimit - allItems.Count;
                    if (remaining > 0)
                    {
                        var matchedCog = await CogForLayerAsync(collectionNumber, cancellationToken);
                        var mappingContext = new StacMappingService.StacItemMappingContext(new StacMappingService.StacItemMappingOptions
                        {
                            Resource = target.Resource,
                            Publication = target.Publication,
                            CollectionId = collectionId,
                            BaseUrl = baseUrl,
                            SelectedProperties = projection?.SelectedProperties,
                            GeometrySrid = Wgs84Srid,
                            CogArtifact = matchedCog
                        });
                        var takeEnd = Math.Min(matchedFeatures.Length, remainingSkip + remaining);
                        for (var i = remainingSkip; i < takeEnd; i++)
                        {
                            allItems.Add(ApplyFieldProjection(
                                StacMappingService.MapFeatureToItem(matchedFeatures[i], mappingContext), projection));
                        }
                    }

                    remainingSkip = 0;
                }

                if (isStorageBound && requestedItemIds is { Length: > 0 } boundItemIds)
                {
                    var matchedFeatures = await StacBoundItemQueryExecutor.QueryAsync(
                        targetReader,
                        storageLayerId,
                        target.Resource,
                        query,
                        boundItemIds,
                        layerQueryResult.CandidateFilter,
                        cancellationToken).ConfigureAwait(false);

                    if (globallyOrderedCandidates is not null)
                    {
                        if (ExceedsGlobalCandidateBudget(globallyOrderedCandidates.Count, matchedFeatures.Length))
                        {
                            StacTelemetry.SetFailed(activity, "aggregate_id_candidate_limit");
                            return StandardErrorHelpers.CreateBadRequest(
                                context,
                                $"ids with sortby supports at most {MaxItemIdCount} matches across selected collections.");
                        }

                        globallyOrderedCandidates.AddRange(matchedFeatures.Select(feature =>
                            new GlobalSearchCandidate(feature, target, projection, resolvedOrder)));
                        totalMatched += matchedFeatures.Length;
                        continue;
                    }

                    await AddMatchesToPageAsync(matchedFeatures).ConfigureAwait(false);
                    continue;
                }

                if (!isStorageBound && requestedItemIds is { Length: > 0 } unboundItemIds)
                {
                    var requestedIdSet = unboundItemIds.ToHashSet(StringComparer.Ordinal);
                    var candidateLimit = checked(Math.Max(unboundItemIds.Length, 1) * 2 + 1);
                    var result = await StacPageReader.ReadAsync(
                        targetReader,
                        storageLayerId,
                        query with
                        {
                            Offset = null,
                            Limit = candidateLimit,
                            OrderBy = null,
                            OutFields = null
                        },
                        true,
                        cancellationToken).ConfigureAwait(false);
                    if (result.Items.Length >= candidateLimit || result.HasMoreResults)
                    {
                        throw new StacItemIdConflictException(
                            $"STAC item id candidate query exceeded the {unboundItemIds.Length}-feature safety limit.");
                    }

                    var matchedPairs = result.Items
                        .Select(feature => (Feature: feature, ItemId: StacMappingService.ResolveItemId(feature, target.Resource)))
                        .Where(candidate => requestedIdSet.Contains(candidate.ItemId))
                        .ToImmutableArray();

                    var duplicateItemId = matchedPairs
                        .GroupBy(static candidate => candidate.ItemId, StringComparer.Ordinal)
                        .FirstOrDefault(static group => group.Skip(1).Any());
                    if (duplicateItemId is not null)
                    {
                        throw new StacItemIdConflictException(
                            $"STAC item id '{duplicateItemId.Key}' resolves to multiple provider features.");
                    }

                    var matchedFeatures = matchedPairs
                        .Select(static candidate => candidate.Feature)
                        .ToImmutableArray();

                    if (globallyOrderedCandidates is not null)
                    {
                        var incomingCount = matchedFeatures.Length;
                        if (ExceedsGlobalCandidateBudget(globallyOrderedCandidates.Count, incomingCount))
                        {
                            StacTelemetry.SetFailed(activity, "aggregate_id_candidate_limit");
                            return StandardErrorHelpers.CreateBadRequest(
                                context,
                                $"ids with sortby supports at most {MaxItemIdCount} matches across selected collections.");
                        }

                        totalMatched += incomingCount;
                        globallyOrderedCandidates.AddRange(matchedFeatures.Select(feature =>
                            new GlobalSearchCandidate(feature, target, projection, resolvedOrder)));
                        continue;
                    }

                    if (query.OrderBy is { IsDefaultOrEmpty: false } unboundOrderBy)
                    {
                        matchedFeatures = FeatureOrdering.Apply(
                            matchedFeatures, new FeatureSort(unboundOrderBy, target.Resource), cancellationToken);
                    }

                    await AddMatchesToPageAsync(matchedFeatures).ConfigureAwait(false);
                    continue;
                }

                if (crossCollectionOrdered is not null)
                {
                    if (query.OrderBy is not { IsDefaultOrEmpty: false } crossCollectionOrder)
                    {
                        throw new InvalidOperationException("A cross-collection STAC sort requires a valid sort order.");
                    }

                    var codePointOrder = crossCollectionOrder
                        .Select(static clause => clause with { ByCodePoint = true })
                        .ToImmutableArray();
                    var sortedPage = await StacPageReader.ReadAsync(
                        targetReader,
                        storageLayerId,
                        query with
                        {
                            Offset = null,
                            Limit = crossCollectionWindow,
                            OrderBy = codePointOrder
                        },
                        omitCount,
                        cancellationToken).ConfigureAwait(false);
                    if (!omitCount)
                    {
                        totalMatched += sortedPage.TotalCount ?? sortedPage.Items.Length;
                    }

                    crossCollectionOrdered.AddRange(sortedPage.Items.Select(feature =>
                        new GlobalSearchCandidate(feature, target, projection, codePointOrder)));
                    // Only the first window rows of the merged order can reach this page,
                    // so retain at most one window across all collections.
                    if (crossCollectionOrdered.Count > crossCollectionWindow)
                    {
                        crossCollectionOrdered = SortGlobalCandidates(crossCollectionOrdered, cancellationToken);
                        crossCollectionOrdered.RemoveRange(
                            crossCollectionWindow,
                            crossCollectionOrdered.Count - crossCollectionWindow);
                    }

                    continue;
                }

                // A feature-reader/query failure must surface as a 500: it propagates to the outer
                // catch, which records the exception on the search.work activity and rethrows so the
                // shared error pipeline maps it to InternalServerError.
                if (omitCount)
                {
                    var (localOffset, updatedSkip, exhausted) = await AdvanceOmitCountSkipAsync(
                        (targetReader, storageLayerId),
                        (query, targets.Length, remainingSkip),
                        cancellationToken);
                    remainingSkip = updatedSkip;

                    if (!exhausted && allItems.Count < pageLimit)
                    {
                        var page = await StacPageReader.ReadAsync(
                            targetReader, storageLayerId,
                            query with { Offset = localOffset, Limit = pageLimit - allItems.Count },
                            true, cancellationToken);
                        var pageCog = await CogForLayerAsync(collectionNumber, cancellationToken);
                        var mappingContext = new StacMappingService.StacItemMappingContext(new StacMappingService.StacItemMappingOptions
                        {
                            Resource = target.Resource,
                            Publication = target.Publication,
                            CollectionId = collectionId,
                            BaseUrl = baseUrl,
                            SelectedProperties = projection?.SelectedProperties,
                            GeometrySrid = Wgs84Srid,
                            CogArtifact = pageCog
                        });
                        foreach (var f in page.Items)
                        {
                            allItems.Add(ApplyFieldProjection(
                                StacMappingService.MapFeatureToItem(f, mappingContext), projection));
                        }
                    }

                    continue;
                }

                if (remainingSkip > 0)
                {
                    var layerCount = await targetReader.CountAsync(storageLayerId, query, cancellationToken);
                    totalMatched += layerCount;

                    if (remainingSkip >= layerCount)
                    {
                        remainingSkip -= (int)Math.Min(layerCount, int.MaxValue);
                        continue;
                    }

                    var remaining = effectiveLimit - allItems.Count;
                    query = query with { Offset = remainingSkip, Limit = remaining };
                    remainingSkip = 0;

                    var result = await StacPageReader.ReadAsync(
                        targetReader, storageLayerId, query, false, cancellationToken, layerCount);
                    var layerCog = await CogForLayerAsync(collectionNumber, cancellationToken);
                    var mappingContext = new StacMappingService.StacItemMappingContext(new StacMappingService.StacItemMappingOptions
                    {
                        Resource = target.Resource,
                        Publication = target.Publication,
                        CollectionId = collectionId,
                        BaseUrl = baseUrl,
                        SelectedProperties = projection?.SelectedProperties,
                        GeometrySrid = Wgs84Srid,
                        CogArtifact = layerCog
                    });
                    foreach (var f in result.Items)
                    {
                        allItems.Add(ApplyFieldProjection(
                            StacMappingService.MapFeatureToItem(f, mappingContext), projection));
                    }
                }
                else if (allItems.Count < effectiveLimit)
                {
                    var remaining = effectiveLimit - allItems.Count;
                    query = query with { Limit = remaining };

                    var result = await targetReader.QueryAsync(storageLayerId, query, cancellationToken);
                    totalMatched += result.TotalCount;

                    var layerCog = await CogForLayerAsync(collectionNumber, cancellationToken);
                    var mappingContext = new StacMappingService.StacItemMappingContext(new StacMappingService.StacItemMappingOptions
                    {
                        Resource = target.Resource,
                        Publication = target.Publication,
                        CollectionId = collectionId,
                        BaseUrl = baseUrl,
                        SelectedProperties = projection?.SelectedProperties,
                        GeometrySrid = Wgs84Srid,
                        CogArtifact = layerCog
                    });
                    foreach (var f in result.Features)
                    {
                        allItems.Add(ApplyFieldProjection(
                            StacMappingService.MapFeatureToItem(f, mappingContext), projection));
                    }
                }
                else
                {
                    totalMatched += await targetReader.CountAsync(storageLayerId, query, cancellationToken);
                }
            }
            readingTarget = null;

            // No collection declared any property the filter references: that is an
            // invalid filter for this catalog, not an empty result set.
            if (!appliedToAnyCollection && inapplicableFilterError is not null && !hasEmptyIdFilter)
            {
                StacTelemetry.SetFailed(activity, "invalid_search_parameters");
                return StandardErrorHelpers.CreateBadRequest(context, inapplicableFilterError);
            }

            if (crossCollectionOrdered is { Count: > 0 })
            {
                crossCollectionOrdered = SortGlobalCandidates(crossCollectionOrdered, cancellationToken);
                var pageCandidates = crossCollectionOrdered
                    .Skip(offset)
                    .Take(effectiveLimit)
                    .ToList();
                foreach (var layer in pageCandidates.Select(candidate => candidate.Target.CollectionNumber).Distinct())
                {
                    await CogForLayerAsync(layer, cancellationToken).ConfigureAwait(false);
                }

                allItems.AddRange(pageCandidates.Select(ProjectCandidate));
            }

            if (globallyOrderedCandidates is not null)
            {
                globallyOrderedCandidates = SortGlobalCandidates(globallyOrderedCandidates, cancellationToken);

                var pageCandidates = globallyOrderedCandidates

                    .Skip(offset)

                    .Take(effectiveLimit)

                    .ToList();
                // Candidates span layers, so warm every one this page touches before
                // projecting - the projection itself cannot await.
                foreach (var layer in pageCandidates.Select(c => c.Target.CollectionNumber).Distinct())
                {
                    await CogForLayerAsync(layer, cancellationToken);
                }

                allItems.AddRange(pageCandidates.Select(ProjectCandidate));
            }

            var hasNextPage = crossCollectionOrdered is not null && omitCount
                ? crossCollectionOrdered.Count > offset + effectiveLimit
                : omitCount && globallyOrderedCandidates is null
                    ? allItems.Count > effectiveLimit
                    : totalMatched > offset + allItems.Count;
            if (allItems.Count > effectiveLimit)
            {
                allItems.Count = effectiveLimit;
            }

            var stacBase = $"{baseUrl}/stac";
            var linksBuilder = ImmutableArray.CreateBuilder<Link>();
            linksBuilder.Add(Link.Create(
                href: $"{stacBase}/search?{BuildSearchQuery(effectiveLimit, offset, request, defaultFilterLangIsText)}",
                rel: RelationTypes.Self,
                type: MediaTypes.GeoJson,
                title: "Search results"));
            linksBuilder.Add(Link.Create(
                href: stacBase,
                rel: StacConstants.StacRelations.Root,
                type: MediaTypes.Json,
                title: "STAC Catalog"));

            var nextOffset = offset + allItems.Count;
            var canReadNextPage = IsReadableOffset(
                context, new SearchOffsetCheck { Offset = nextOffset, TargetCount = targets.Length, OmitCount = omitCount });
            if (hasNextPage && canReadNextPage && allItems.Count > 0 &&
                (crossCollectionOrdered is null || TryGetCrossCollectionWindow(nextOffset, effectiveLimit, pageLimit, out _)))
            {
                linksBuilder.Add(isPostSearch
                    ? CreatePostNextLink(stacBase, nextOffset)
                    : Link.Create(
                        href: $"{stacBase}/search?{BuildSearchQuery(effectiveLimit, nextOffset, request, defaultFilterLangIsText)}",
                        rel: "next",
                        type: MediaTypes.GeoJson,
                        title: "Next page"));
            }

            var response = new StacItemCollection
            {
                Features = allItems.ToImmutable(),
                Links = linksBuilder.ToImmutable(),
                NumberReturned = allItems.Count,
                NumberMatched = omitCount ? null : totalMatched,
                Context = new StacSearchContext
                {
                    Returned = allItems.Count,
                    Matched = omitCount ? null : totalMatched,
                    Limit = effectiveLimit
                }
            };

            StacLog.SearchReturned(logger, allItems.Count);
            StacTelemetry.SetResultCount(activity, allItems.Count, omitCount ? null : totalMatched);
            return Results.Json(response, StacJsonContext.Default.StacItemCollection, MediaTypes.GeoJson);
        }
        catch (StacItemIdConflictException ex)
        {
            StacTelemetry.RecordException(activity, ex);
            StacLog.OperationFailed(logger, ex);
            return StandardErrorHelpers.CreateConflict(
                context, "The requested STAC item id is not unique.");
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            StacTelemetry.RecordException(activity, ex);
            throw;
        }
        // honua-allow: HN0006a IsMissingStorage matches only DbException SqlState 42P01/3F000.
        catch (Exception ex) when (readingTarget is { } missing && StacSearchTargetSkip.IsMissingStorage(ex) && StacSearchTargetSkip.TryClaim(context, request, targets))
        {
            return await ExecuteSearchAcrossPublicationsAsync(request, offset, context, baseUrl, featureReader, geometryService,
                filterProcessor, defaultFilterLangIsText, logger, StacSearchTargetSkip.Without(logger, targets, new(missing, ex)),
                requestedItemIds, effectiveLimit, isPostSearch, cogArtifactLocator).ConfigureAwait(false);
        }
        // Not an endpoint boundary: this rethrows after tagging the shared search activity,
        // so the outer HandleSearch catch (which logs and maps to a 500) still applies.
        catch (Exception ex)
        {
            StacTelemetry.RecordException(activity, ex);
            throw;
        }
    }

    private readonly record struct GlobalSearchCandidate(
        Feature Feature,
        StacV2Lookups.ResolvedStacPublication Target,
        StacFieldProjection? Projection,
        ImmutableArray<OrderByClause> OrderBy);

    private static bool ExceedsGlobalCandidateBudget(int currentCount, int incomingCount)
        => incomingCount > MaxItemIdCount - currentCount;

    private static bool TryGetCrossCollectionWindow(int offset, int effectiveLimit, int pageLimit, out int window)
    {
        window = 0;
        if (offset < 0 || effectiveLimit < 1 || pageLimit < effectiveLimit ||
            (long)offset + effectiveLimit > StacConstants.MaxSearchLimit)
        {
            return false;
        }

        window = offset + pageLimit;
        return true;
    }

    private static List<GlobalSearchCandidate> SortGlobalCandidates(
        IEnumerable<GlobalSearchCandidate> candidates, CancellationToken cancellationToken)
        => [.. RequestedSort.OrderUntilCancelled(candidates, CompareGlobalCandidates, cancellationToken)];

    private static int CompareGlobalCandidates(GlobalSearchCandidate left, GlobalSearchCandidate right)
    {
        var comparison = FeatureOrdering.CompareResolved(
            left.Feature,
            left.Target.Resource,
            left.OrderBy,
            right.Feature,
            right.Target.Resource,
            right.OrderBy);
        if (comparison == 0)
        {
            comparison = left.Target.LayerIndex.CompareTo(right.Target.LayerIndex);
        }

        // Collections of one dataset can hold the same item, and pages need one fixed order.
        return comparison != 0
            ? comparison
            : string.CompareOrdinal(left.Target.Publication.Metadata.Id, right.Target.Publication.Metadata.Id);
    }

    private static async Task<(bool IsSuccess, FeatureQuery Query, StacFieldProjection? Projection, FilterExpression? CandidateFilter, string? Error, bool IsCollectionInapplicable)> TryBuildLayerQuery(
        StacSearchRequest request,
        MetadataV2Object resource,
        ImmutableArray<string>? requestedItemIds,
        IGeometryService geometryService,
        Cql2FilterProcessor filterProcessor,
        bool defaultFilterLangIsText,
        string collectionId,
        bool isStorageBound,
        IReadOnlyList<MetadataV2Object>? crossCollectionResources,
        CancellationToken cancellationToken)
    {
        var resourceSrid = resource.ReadSrid() ?? Wgs84Srid;
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = resourceSrid,
            OutputSrid = Wgs84Srid
        };
        StacFieldProjection? projection = null;
        string? error = null;

        if (request.Bbox is { IsDefault: false } bboxArr)
        {
            if (!StacFilterHelpers.TryExtractBbox2D(
                    bboxArr,
                    out var west,
                    out var south,
                    out var east,
                    out var north,
                    out error))
            {
                return (false, query, projection, null, error, false);
            }

            if (request.Intersects.HasValue)
            {
                error = "bbox and intersects cannot be combined.";
                return (false, query, projection, null, error, false);
            }

            query = query with
            {
                SpatialFilter = StacFilterHelpers.CreateBboxSpatialFilter(
                    west: west, south: south, east: east, north: north)
            };
        }

        if (request.Intersects.HasValue)
        {
            if (!StacFilterHelpers.TryCreateIntersectsSpatialFilter(
                    request.Intersects.Value.GetRawText(),
                    geometryService,
                    out var intersectsSpatialFilter,
                    out var intersectsError))
            {
                error = intersectsError;
                return (false, query, projection, null, error, false);
            }

            if (intersectsSpatialFilter.HasValue)
            {
                query = query with { SpatialFilter = intersectsSpatialFilter };
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Datetime))
        {
            // Syntax is validated before selecting targets; undated targets are excluded above.
            var temporalFilter = StacFilterHelpers.ParseDatetime(request.Datetime, resource);
            if (temporalFilter is not null)
            {
                query = query with { TemporalFilter = temporalFilter };
            }
        }

        var filterQueryResult = await TryResolveFilterQuery(
            request,
            resource,
            filterProcessor,
            defaultFilterLangIsText,
            collectionId,
            crossCollectionResources,
            cancellationToken);
        if (!filterQueryResult.IsSuccess)
        {
            error = filterQueryResult.Error;
            // An unresolvable property is a statement about *this* collection's schema,
            // not about the filter. Reported separately so a multi-collection item
            // search can skip the collection rather than reject the whole request; the
            // caller still returns this error when no collection can satisfy the filter.
            return (false, query, projection, null, error, filterQueryResult.IsUnknownField);
        }

        FilterExpression? candidateFilter = null;
        if (isStorageBound && requestedItemIds is { Length: > 0 } && filterQueryResult.Expression is not null)
        {
            if (InMemoryFilterEvaluator.ExceedsMaxDepth(filterQueryResult.Expression) ||
                !InMemoryFilterEvaluator.TryValidateStreamingExpression(filterQueryResult.Expression, out _))
            {
                error = "filter expression is not supported when combined with ids for a storage-bound collection.";
                return (false, query, projection, null, error, false);
            }

            candidateFilter = filterQueryResult.Expression;
        }
        else if (filterQueryResult.SqlFilter is not null)
        {
            query = query with { SqlFilter = filterQueryResult.SqlFilter };
        }

        if (requestedItemIds is { Length: > 0 } itemIds && !isStorageBound)
        {
            query = query with
            {
                SqlFilter = SqlFragmentHelpers.CombineSqlFilters(
                    query.SqlFilter,
                    BuildItemIdsSqlFilter(resource, itemIds, includeObjectIdFallback: true))
            };
        }

        var ordered = TryApplySortAndFieldSelection(request, resource, query);
        return ordered.IsSuccess
            ? (true, ordered.Query, ordered.Projection, candidateFilter, null, false)
            : (false, ordered.Query, ordered.Projection, null, ordered.Error, false);
    }

    internal static (bool IsSuccess, FeatureQuery Query, StacFieldProjection? Projection, string? Error) TryApplySortAndFieldSelection(
        StacSearchRequest request,
        MetadataV2Object resource,
        FeatureQuery query)
    {
        if (request.Sortby is { IsDefault: false } sortby && sortby.Length > 0)
        {
            if (!TryBuildSortOrder(resource, sortby, out var orderBy, out var sortError))
            {
                return (false, query, null, sortError);
            }

            query = query with { OrderBy = orderBy };
        }

        if (request.Fields is null)
        {
            return (true, query, null, null);
        }

        if (!TryBuildFieldSelection(resource, request.Fields, out var outFields, out var projection, out var fieldError))
        {
            return (false, query, projection, fieldError);
        }

        return (true, query with { OutFields = WithSortFieldsRead(resource, outFields, query.OrderBy) }, projection, null);
    }

    // Results from several collections are merged by comparing each row's sort values, so the
    // sort fields are read even when the fields selection leaves them out of the response.
    private static ImmutableArray<string> WithSortFieldsRead(
        MetadataV2Object resource,
        ImmutableArray<string> outFields,
        ImmutableArray<OrderByClause>? orderBy)
    {
        if (outFields.IsDefault || orderBy is not { IsDefaultOrEmpty: false } clauses)
        {
            return outFields;
        }

        var readableFields = resource.VisibleSchemaFields()
            .Select(field => field.Name)
            .Where(name => !IsReservedAttributeProjectionName(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unreadSortFields = clauses
            .Select(clause => clause.Field)
            .Where(readableFields.Contains)
            .Where(field => !outFields.Contains(field, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return outFields.AddRange(unreadSortFields);
    }

    private static async Task<(bool IsSuccess, SqlFragment? SqlFilter, FilterExpression? Expression, string? Error, bool IsUnknownField)> TryResolveFilterQuery(
        StacSearchRequest request,
        MetadataV2Object resource,
        Cql2FilterProcessor filterProcessor,
        bool defaultFilterLangIsText,
        string collectionId,
        IReadOnlyList<MetadataV2Object>? crossCollectionResources,
        CancellationToken cancellationToken)
    {
        var visibleCrossCollection = crossCollectionResources is null
            ? null
            : crossCollectionResources.Select(static candidate => candidate.WithoutHiddenSchemaFields()).ToArray();
        var result = await filterProcessor.ProcessFilterAsync(
            resource.WithoutHiddenSchemaFields(),
            request.Filter,
            request.FilterLang,
            request.FilterCrs,
            defaultFilterLangIsText,
            cancellationToken,
            collectionId,
            visibleCrossCollection).ConfigureAwait(false);

        return result.IsSuccess
            ? (true, result.SqlFilter, result.Expression, null, false)
            : (false, null, null, result.ErrorMessage, result.IsUnknownField);
    }

    internal static bool TryBuildSortOrder(
        MetadataV2Object resource,
        ImmutableArray<StacSortDefinition> sortby,
        out ImmutableArray<OrderByClause> orderBy,
        out string? error)
    {
        var availableFields = resource.VisibleSchemaFields()
            .ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        var orderByBuilder = ImmutableArray.CreateBuilder<OrderByClause>(sortby.Length);

        var requestedFields = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sort in sortby)
        {
            if (string.IsNullOrWhiteSpace(sort.Field))
            {
                error = "sortby contains an empty field name.";
                orderBy = default;
                return false;
            }

            if (!TryResolveCanonicalSortField(resource, sort.Field, availableFields, out var normalizedField, out var fieldType))
            {
                error = $"Unknown sort field '{sort.Field}'.";
                orderBy = default;
                return false;
            }

            var ascending = string.Equals(sort.Direction, "asc", StringComparison.OrdinalIgnoreCase);
            if (!ascending && !string.Equals(sort.Direction, "desc", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Invalid sort direction '{sort.Direction}'. Use 'asc' or 'desc'.";
                orderBy = default;
                return false;
            }

            // A repeated field never breaks a tie that its first use left.
            if (requestedFields.Add(sort.Field))
            {
                orderByBuilder.Add(new OrderByClause(normalizedField, ascending, fieldType));
            }
        }

        error = null;
        orderBy = orderByBuilder.ToImmutable();
        return true;
    }

    private static bool TryResolveCanonicalSortField(
        MetadataV2Object resource,
        string requestedField,
        Dictionary<string, MetadataV2Field> availableFields,
        out string fieldName,
        out MetadataV2FieldType? fieldType)
    {
        fieldName = string.Empty;
        fieldType = null;
        if (!TryNormalizePropertyName(requestedField, out var normalized))
        {
            return false;
        }

        if (string.Equals(normalized, "id", StringComparison.OrdinalIgnoreCase))
        {
            var identity = StacItemIdentity.Resolve(resource);
            fieldName = identity.Field?.Name ?? "objectid";
            fieldType = identity.Field?.Type ?? MetadataV2FieldType.Integer;
            return true;
        }

        if (string.Equals(normalized, "datetime", StringComparison.OrdinalIgnoreCase))
        {
            var configuredTime = resource.ReadTemporalFields().StartTimeField;
            if (!string.IsNullOrWhiteSpace(configuredTime) &&
                availableFields.TryGetValue(configuredTime, out var configuredField))
            {
                fieldName = configuredField.Name;
                fieldType = configuredField.Type;
                return true;
            }

            foreach (var candidate in TemporalFieldDefaults.TemporalFallbackFieldNames)
            {
                if (availableFields.TryGetValue(candidate, out var temporalField) &&
                    temporalField.Type is MetadataV2FieldType.Date
                        or MetadataV2FieldType.DateTime
                        or MetadataV2FieldType.Time
                        or MetadataV2FieldType.TimestampOffset)
                {
                    fieldName = temporalField.Name;
                    fieldType = temporalField.Type;
                    return true;
                }
            }

            // Items without a source temporal value all receive the same deterministic
            // fallback instant. Primary-key ordering is therefore the only meaningful and
            // stable order for this otherwise valid canonical sort field.
            var primaryId = resource.FindPrimaryIdField();
            fieldName = primaryId?.Name ?? "objectid";
            fieldType = primaryId?.Type ?? MetadataV2FieldType.Integer;
            return true;
        }

        if (!availableFields.TryGetValue(normalized, out var schemaField))
        {
            return false;
        }

        fieldName = schemaField.Name;
        fieldType = schemaField.Type;
        return true;
    }

    // A field that the collection does not have is left out without an error, as the Fields extension requires.
    internal static bool TryBuildFieldSelection(
        MetadataV2Object resource,
        StacFieldsExtension fields,
        out ImmutableArray<string> outFields,
        out StacFieldProjection? projection,
        out string? error)
    {
        var availableFields = resource.VisibleSchemaFields()
            .Where(field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
        // `datetime` and `id` are STAC canonical properties. They can be named in
        // include only; include-all must continue to select physical schema fields
        // so synthetic names are never sent to a provider as requested columns.
        var canonicalFields = new Dictionary<string, MetadataV2Field>(availableFields, StringComparer.OrdinalIgnoreCase)
        {
            ["datetime"] = new MetadataV2Field { Name = "datetime", Type = MetadataV2FieldType.DateTime, Nullable = true },
            ["id"] = new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.String, Nullable = true }
        };

        var includeAll = false;
        var requestedIncludes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requestedExcludes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var includedTopLevelFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludedTopLevelFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isIncludeMode = fields.Includes is { IsDefault: false, Length: > 0 };

        // BH2-009: The STAC Fields Extension spec requires that the eight required item fields
        // (id, type, geometry, bbox, links, assets, properties, stac_version) are always returned
        // in include mode unless explicitly excluded by the caller.  Seed them unconditionally so
        // ShouldIncludeTopLevelField does not null them out when the caller only named
        // property-path includes (e.g. ?fields=+properties.cloud_cover).
        if (isIncludeMode)
        {
            ReadOnlySpan<string> required = ["id", "type", "geometry", "bbox", "links", "assets", "properties", "stac_version"];
            foreach (var field in required)
            {
                includedTopLevelFields.Add(field);
            }
        }

        if (fields.Includes is { IsDefault: false } includes && includes.Length > 0)
        {
            foreach (var include in includes)
            {
                var isPropertyPath = IsPrefixedPropertyName(include);
                if (!TryNormalizePropertyName(include, out var normalized))
                {
                    error = $"Invalid fields include value '{include}'.";
                    outFields = default;
                    projection = null;
                    return false;
                }

                if (!isPropertyPath && IsTopLevelItemField(normalized))
                {
                    includedTopLevelFields.Add(normalized);
                    continue;
                }

                if (IsPropertiesWildcard(include))
                {
                    includeAll = true;
                    includedTopLevelFields.Add("properties");
                    continue;
                }

                if (canonicalFields.ContainsKey(normalized))
                {
                    requestedIncludes.Add(normalized);
                }
            }
        }
        else
        {
            includeAll = true;
        }

        if (fields.Excludes is { IsDefault: false } excludes && excludes.Length > 0)
        {
            foreach (var exclude in excludes)
            {
                var isPropertyPath = IsPrefixedPropertyName(exclude);
                if (!TryNormalizePropertyName(exclude, out var normalized))
                {
                    error = $"Invalid fields exclude value '{exclude}'.";
                    outFields = default;
                    projection = null;
                    return false;
                }

                if (!isPropertyPath && IsTopLevelItemField(normalized))
                {
                    excludedTopLevelFields.Add(normalized);
                    continue;
                }

                if (IsPropertiesWildcard(exclude))
                {
                    excludedTopLevelFields.Add("properties");
                    continue;
                }

                requestedExcludes.Add(normalized);
            }
        }

        var resolvedSelection = includeAll
            ? availableFields.Keys.Where(field => !requestedExcludes.Contains(field))
            : requestedIncludes.Where(field => !requestedExcludes.Contains(field));

        var selected = resolvedSelection
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var temporalFields = resource.ReadTemporalFields();
        var timeField = temporalFields.StartTimeField;
        var endTimeField = temporalFields.EndTimeField;
        var requiresUnprojectedAttributes = selected.Any(IsReservedAttributeProjectionName);
        var queryFields = requiresUnprojectedAttributes
            ? default
            : selected.Length == 0
                ? ImmutableArray<string>.Empty
                : availableFields.Values
                    .Where(field => selected.Contains(field.Name))
                    .Select(field => field.Name)
                    .ToImmutableArray();

        if (!requiresUnprojectedAttributes &&
            !string.IsNullOrWhiteSpace(timeField) &&
            !queryFields.Contains(timeField, StringComparer.OrdinalIgnoreCase))
        {
            queryFields = queryFields.Add(timeField!);
        }

        if (!requiresUnprojectedAttributes &&
            !string.IsNullOrWhiteSpace(endTimeField) &&
            !queryFields.Contains(endTimeField, StringComparer.OrdinalIgnoreCase))
        {
            queryFields = queryFields.Add(endTimeField!);
        }

        // When no explicit time fields are configured, the mapper falls back to well-known
        // temporal attribute names (created_at, updated_at, etc.). Ensure those candidates
        // are projected so datetime population still works under fields selection.
        if (!requiresUnprojectedAttributes && string.IsNullOrWhiteSpace(timeField))
        {
            ReadOnlySpan<string> fallbackCandidates = TemporalFieldDefaults.TemporalFallbackFieldNames;
            foreach (var candidate in fallbackCandidates)
            {
                if (availableFields.TryGetValue(candidate, out var field) &&
                    field.Type is MetadataV2FieldType.Date
                        or MetadataV2FieldType.DateTime
                        or MetadataV2FieldType.Time
                        or MetadataV2FieldType.TimestampOffset &&
                    !queryFields.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                {
                    queryFields = queryFields.Add(candidate);
                }
            }
        }

        if (!requiresUnprojectedAttributes)
        {
            foreach (var idField in ItemIdFieldsReadByTheMapper(resource))
            {
                if (!queryFields.Contains(idField.Name, StringComparer.OrdinalIgnoreCase))
                {
                    queryFields = queryFields.Add(idField.Name);
                }
            }
        }

        outFields = queryFields;
        var selectedProperties = selected.Length == 0
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        if (selectedProperties.Count > 0)
        {
            includedTopLevelFields.Add("properties");
        }

        projection = new StacFieldProjection(
            selectedProperties,
            isIncludeMode,
            includedTopLevelFields,
            excludedTopLevelFields);
        error = null;
        return true;
    }

    // The item mapper reads a declared item id field, and its links use the declared primary id;
    // an undeclared identity falls back to the feature's own object id, which every read returns.
    private static IEnumerable<MetadataV2Field> ItemIdFieldsReadByTheMapper(MetadataV2Object resource)
    {
        var itemIdentity = StacItemIdentity.Resolve(resource);
        if (itemIdentity is { IsDeclaredIdentity: true, Field: { } declared })
        {
            yield return declared;
        }

        if (resource.FindPrimaryIdField() is { } primary
            && primary.SemanticRoles.Contains("id.primary", StringComparer.OrdinalIgnoreCase))
        {
            yield return primary;
        }
    }

    private static StacItem ApplyFieldProjection(StacItem item, StacFieldProjection? projection)
    {
        if (projection is null || !projection.HasTopLevelRules)
        {
            return item;
        }

        return item with
        {
            StacVersion = ShouldIncludeTopLevelField(projection, "stac_version") ? item.StacVersion : null,
            Type = ShouldIncludeTopLevelField(projection, "type") ? item.Type : null,
            Id = ShouldIncludeTopLevelField(projection, "id") ? item.Id : null,
            Geometry = ShouldIncludeTopLevelField(projection, "geometry") ? item.Geometry : null,
            Bbox = ShouldIncludeTopLevelField(projection, "bbox") ? item.Bbox : null,
            Properties = ShouldIncludeTopLevelField(projection, "properties") ? item.Properties : null,
            Links = ShouldIncludeTopLevelField(projection, "links") ? item.Links : null,
            Assets = ShouldIncludeTopLevelField(projection, "assets") ? item.Assets : null,
            Collection = ShouldIncludeTopLevelField(projection, "collection") ? item.Collection : null,
            StacExtensions = ShouldIncludeTopLevelField(projection, "stac_extensions") ? item.StacExtensions : null
        };
    }

    private static bool ShouldIncludeTopLevelField(StacFieldProjection projection, string field)
        => projection.IsIncludeMode
            ? projection.IncludedTopLevelFields.Contains(field)
            : !projection.ExcludedTopLevelFields.Contains(field);

    internal sealed record StacFieldProjection(
        IReadOnlySet<string>? SelectedProperties,
        bool IsIncludeMode,
        IReadOnlySet<string> IncludedTopLevelFields,
        IReadOnlySet<string> ExcludedTopLevelFields)
    {
        public bool HasTopLevelRules
            => IsIncludeMode || ExcludedTopLevelFields.Count > 0;
    }

    private static bool TryBuildSearchRequestFromGet(
        int? limit,
        string? datetime,
        string? bbox,
        string? collections,
        string? ids,
        string? intersects,
        string? fields,
        string? sortby,
        string? filter,
        string? filterLang,
        string? filterCrs,
        bool defaultFilterLangIsText,
        out StacSearchRequest request,
        out string? error)
    {
        request = new StacSearchRequest
        {
            Limit = limit,
            Datetime = datetime
        };
        error = null;

        if (!string.IsNullOrWhiteSpace(bbox))
        {
            if (!TryParseBbox(bbox, out var bboxValues, out error))
            {
                return false;
            }

            request = request with { Bbox = bboxValues };
        }

        if (!string.IsNullOrWhiteSpace(collections))
        {
            // STAC API spec: collections are string IDs — accept any non-empty token, not just integers.
            if (!TryParseStringTokens(collections, out var collectionValues, out error))
            {
                return false;
            }

            error = ValidateCollectionCount(collectionValues);
            if (error is not null)
            {
                return false;
            }

            request = request with { Collections = collectionValues };
        }

        if (!string.IsNullOrWhiteSpace(ids))
        {
            if (!TryParseStringTokens(ids, out var idValues, out error))
            {
                return false;
            }

            request = request with { Ids = idValues };
        }

        if (!string.IsNullOrWhiteSpace(intersects))
        {
            if (!TryParseJsonElement(intersects, out var intersectsElement, out error))
            {
                return false;
            }

            request = request with { Intersects = intersectsElement };
        }

        if (!string.IsNullOrWhiteSpace(fields))
        {
            if (!TryParseFieldsParameter(fields, out var fieldsExtension, out error))
            {
                return false;
            }

            request = request with { Fields = fieldsExtension };
        }

        if (!string.IsNullOrWhiteSpace(sortby))
        {
            if (!TryParseSortByParameter(sortby, out var sortDefinitions, out error))
            {
                return false;
            }

            request = request with { Sortby = sortDefinitions };
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            var resolvedFilterLang = Cql2FilterProcessor.ResolveFilterLanguage(
                filterLang,
                CreateJsonStringElement(filter),
                defaultFilterLangIsText);
            if (resolvedFilterLang is null)
            {
                error = $"Invalid filter-lang '{filterLang}'.";
                return false;
            }

            if (resolvedFilterLang.Value == FilterLanguage.Cql2Json)
            {
                if (!TryParseJsonElement(filter, out var filterElement, out error))
                {
                    return false;
                }

                request = request with { Filter = filterElement, FilterLang = NormalizeFilterLang(filterLang), FilterCrs = filterCrs };
            }
            else
            {
                request = request with
                {
                    Filter = CreateJsonStringElement(filter),
                    FilterLang = NormalizeFilterLang(filterLang),
                    FilterCrs = filterCrs
                };
            }
        }
        else if (!string.IsNullOrWhiteSpace(filterLang) || !string.IsNullOrWhiteSpace(filterCrs))
        {
            error = "filter-lang and filter-crs require a filter parameter.";
            return false;
        }

        return true;
    }

    internal static string? ValidateCollectionCount(ImmutableArray<string> collections)
        => collections.Length > MaxSearchCollections
            ? $"collections supports at most {MaxSearchCollections} entries."
            : null;

    private static bool TryParseBbox(string bbox, out ImmutableArray<double> values, out string? error)
    {
        values = default;
        var parsed = BoundingBoxOrdinates.Parse(bbox);
        if (!parsed.Succeeded)
        {
            error = "bbox must contain four or six finite numeric values.";
            return false;
        }

        if (!StacFilterHelpers.TryExtractBbox2D(parsed.Ordinates, out _, out _, out _, out _, out error))
        {
            return false;
        }

        values = ImmutableArray.Create(parsed.Ordinates);
        error = null;
        return true;
    }

    private static bool TryParseCsvValues<T>(
        string value,
        TryParseDelegate<T> tryParse,
        out ImmutableArray<string> results,
        out string? error)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var trimmed in value.Split(',', StringSplitOptions.None).Select(token => token.Trim()))
        {
            if (trimmed.Length == 0)
            {
                results = default;
                error = "Parameter contains an empty value.";
                return false;
            }

            if (!tryParse(trimmed, out _))
            {
                results = default;
                error = $"Invalid value '{trimmed}'.";
                return false;
            }

            builder.Add(trimmed);
        }

        results = builder.ToImmutable();
        error = null;
        return true;
    }

    private static bool TryParseJsonElement(string value, out JsonElement element, out string? error)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            element = document.RootElement.Clone();
            error = null;
            return true;
        }
        catch (JsonException)
        {
            element = default;
            error = "Invalid JSON value.";
            return false;
        }
    }

    private static JsonElement CreateJsonStringElement(string value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(value);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static string? NormalizeFilterLang(string? filterLang)
    {
        if (string.IsNullOrWhiteSpace(filterLang))
        {
            return null;
        }

        return filterLang.Trim().ToLowerInvariant() switch
        {
            "cql2-text" => "cql2-text",
            "cql2-json" => "cql2-json",
            _ => null
        };
    }

    internal static bool TryParseFieldsParameter(string fields, out StacFieldsExtension? result, out string? error)
    {
        var includeAll = false;
        var includes = ImmutableArray.CreateBuilder<string>();
        var excludes = ImmutableArray.CreateBuilder<string>();

        foreach (var trimmed in fields.Split(',', StringSplitOptions.None).Select(token => token.Trim()))
        {
            if (trimmed.Length == 0)
            {
                result = null;
                error = "fields contains an empty value.";
                return false;
            }

            var isExclude = trimmed[0] == '-';
            var isInclude = trimmed[0] == '+';
            var fieldExpression = (isExclude || isInclude ? trimmed[1..] : trimmed).Trim();
            if (!TryNormalizePropertyName(fieldExpression, out var normalized))
            {
                result = null;
                error = $"Invalid fields value '{trimmed}'.";
                return false;
            }

            if (IsPropertiesWildcard(fieldExpression))
            {
                // An excluded 'properties'/'properties.*'/'*' must produce an exclusion entry
                // (matching POST body semantics) rather than setting the include-all flag.
                if (isExclude)
                {
                    excludes.Add("properties");
                }
                else
                {
                    includeAll = true;
                }
                continue;
            }

            var fieldName = IsPrefixedPropertyName(fieldExpression)
                ? fieldExpression
                : normalized;

            if (isExclude)
            {
                excludes.Add(fieldName);
            }
            else
            {
                includes.Add(fieldName);
            }
        }

        if (includeAll && includes.Count == 0 && excludes.Count == 0)
        {
            result = null;
            error = null;
            return true;
        }

        if (includeAll && includes.Count > 0)
        {
            includes.Add("properties");
        }

        result = new StacFieldsExtension
        {
            Includes = includes.Count > 0 ? includes.ToImmutable() : null,
            Excludes = excludes.Count > 0 ? excludes.ToImmutable() : null
        };
        error = null;
        return true;
    }

    private static bool TryParseSortByParameter(string sortby, out ImmutableArray<StacSortDefinition>? result, out string? error)
    {
        var builder = ImmutableArray.CreateBuilder<StacSortDefinition>();
        foreach (var trimmed in sortby.Split(',', StringSplitOptions.None).Select(token => token.Trim()))
        {
            if (trimmed.Length == 0)
            {
                result = null;
                error = "sortby contains an empty value.";
                return false;
            }

            var direction = "asc";
            var field = trimmed;
            if (trimmed[0] == '-')
            {
                direction = "desc";
                field = trimmed[1..];
            }
            else if (trimmed[0] == '+')
            {
                field = trimmed[1..];
            }

            if (string.IsNullOrWhiteSpace(field))
            {
                result = null;
                error = "sortby contains an empty field name.";
                return false;
            }

            builder.Add(new StacSortDefinition
            {
                Field = field,
                Direction = direction
            });
        }

        result = builder.ToImmutable();
        error = null;
        return true;
    }

    private static bool TryParseIntegerTokenSet(
        string value,
        out ImmutableArray<string> parsedValues,
        out string? error)
        => TryParseCsvValues(
            value,
            static (string input, out int parsed) => int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed),
            out parsedValues,
            out error);

    private static bool TryParseStringTokens(
        string value,
        out ImmutableArray<string> parsedValues,
        out string? error)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var trimmed in value.Split(',', StringSplitOptions.None).Select(token => token.Trim()))
        {
            if (trimmed.Length == 0)
            {
                parsedValues = default;
                error = "ids contains an empty value.";
                return false;
            }

            builder.Add(trimmed);
        }

        parsedValues = builder.ToImmutable();
        error = null;
        return true;
    }

    private static bool TryParseIntegerTokenSet(
        ImmutableArray<string> values,
        out HashSet<int> parsedValues,
        out string? error)
    {
        parsedValues = new HashSet<int>();
        foreach (var value in values)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                error = $"Invalid integer value '{value}'.";
                parsedValues = new HashSet<int>();
                return false;
            }

            parsedValues.Add(parsed);
        }

        error = null;
        return true;
    }

    private static bool TryNormalizeIdTokenSet(
        ImmutableArray<string> values,
        out ImmutableArray<string> normalizedValues,
        out string? error)
    {
        var builder = ImmutableArray.CreateBuilder<string>();
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                error = "ids contains an empty value.";
                normalizedValues = default;
                return false;
            }

            var normalized = value.Trim();
            if (!distinct.Add(normalized))
            {
                continue;
            }

            if (builder.Count == MaxItemIdCount)
            {
                error = $"ids supports at most {MaxItemIdCount} distinct values.";
                normalizedValues = default;
                return false;
            }

            builder.Add(normalized);
        }

        normalizedValues = builder.ToImmutable();
        error = null;
        return true;
    }

    private static SqlFragment BuildItemIdsSqlFilter(
        MetadataV2Object resource,
        ImmutableArray<string> itemIds,
        bool includeObjectIdFallback)
    {
        var distinctIds = itemIds
            .Where(static itemId => !string.IsNullOrWhiteSpace(itemId))
            .Select(static itemId => itemId.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var numericObjectIds = distinctIds
            .Select(static itemId => long.TryParse(
                itemId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var objectId)
                    ? objectId
                    : (long?)null)
            .Where(static objectId => objectId.HasValue)
            .Select(static objectId => objectId!.Value)
            .Distinct()
            .ToArray();

        var clauses = StacItemIdWhereBuilder.UnboundAttributeNames(resource)
            .Select(static name => $"attributes->>'{name.Replace("'", "''", StringComparison.Ordinal)}' = ANY(@p0)")
            .ToList();
        var parameters = new List<object?> { distinctIds };

        if (includeObjectIdFallback && numericObjectIds.Length > 0)
        {
            clauses.Add("objectid = ANY(@p1)");
            parameters.Add(numericObjectIds);
        }

        return new SqlFragment($"({string.Join(" OR ", clauses)})", parameters);
    }

    private static bool TryNormalizePropertyName(string name, out string normalized)
    {
        normalized = name.Trim();
        if (normalized.Length == 0)
        {
            return false;
        }

        if (normalized.StartsWith("properties.", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["properties.".Length..];
        }

        return normalized.Length > 0;
    }

    private static bool IsPrefixedPropertyName(string name)
        => name.Trim().StartsWith("properties.", StringComparison.OrdinalIgnoreCase);

    private static bool IsPropertiesWildcard(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Equals("properties", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("*", StringComparison.Ordinal) ||
            trimmed.Equals("properties.*", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReservedAttributeProjectionName(string name)
        => name.Equals("id", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("objectid", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("object_id", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("layer_id", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("geometry", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("attributes", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("created_at", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("updated_at", StringComparison.OrdinalIgnoreCase);

    private static bool IsTopLevelItemField(string name)
        => name.Equals("geometry", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("bbox", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("id", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("type", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("links", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("assets", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("collection", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("stac_version", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("stac_extensions", StringComparison.OrdinalIgnoreCase);

    internal static string BuildSearchQuery(int limit, int offset, StacSearchRequest request, bool defaultFilterLangIsText)
    {
        // Emit "next=offset:N". "token" remains a portal credential on the query
        // string. POST next links still carry the same cursor in the JSON body.
        var paginationToken = StacContinuationTokens.Prefix + offset.ToString(CultureInfo.InvariantCulture);
        var query = new List<string>
        {
            $"limit={limit}",
            $"{StacContinuationTokens.QueryParameter}={Uri.EscapeDataString(paginationToken)}"
        };

        if (request.Bbox is { IsDefault: false } bboxArr && bboxArr.Length >= 4)
        {
            query.Add("bbox=" + string.Join(",", bboxArr.Select(v => v.ToString(CultureInfo.InvariantCulture))));
        }

        if (!string.IsNullOrWhiteSpace(request.Datetime))
        {
            query.Add($"datetime={Uri.EscapeDataString(request.Datetime)}");
        }

        if (request.Collections is { IsDefault: false } cols && cols.Length > 0)
        {
            // BH2-010: encode each collection ID individually so that commas WITHIN an ID
            // become %2C while the inter-ID separator remains a literal comma.  The old code
            // encoded the already-joined string, turning the separator comma into %2C as well,
            // making it impossible for TryParseStringTokens to reconstruct the original IDs.
            query.Add($"collections={string.Join(",", cols.Select(Uri.EscapeDataString))}");
        }

        if (request.Ids is { IsDefault: false } ids && ids.Length > 0)
        {
            // BH2-010: same per-ID encoding fix applied to item IDs.
            query.Add($"ids={string.Join(",", ids.Select(Uri.EscapeDataString))}");
        }

        if (request.Intersects.HasValue)
        {
            query.Add($"intersects={Uri.EscapeDataString(request.Intersects.Value.GetRawText())}");
        }

        if (request.Fields is not null)
        {
            var fieldTokens = new List<string>();
            if (request.Fields.Includes is { IsDefault: false } includes && includes.Length > 0)
            {
                fieldTokens.AddRange(includes);
            }

            if (request.Fields.Excludes is { IsDefault: false } excludes && excludes.Length > 0)
            {
                fieldTokens.AddRange(excludes.Select(field => "-" + field));
            }

            if (fieldTokens.Count > 0)
            {
                query.Add($"fields={Uri.EscapeDataString(string.Join(",", fieldTokens))}");
            }
        }

        if (request.Sortby is { IsDefault: false } sortby && sortby.Length > 0)
        {
            var sortTokens = sortby.Select(sort => string.Equals(sort.Direction, "desc", StringComparison.OrdinalIgnoreCase)
                ? "-" + sort.Field
                : sort.Field);
            query.Add($"sortby={Uri.EscapeDataString(string.Join(",", sortTokens))}");
        }

        if (request.Filter.HasValue)
        {
            query.Add($"filter={Uri.EscapeDataString(
                request.Filter.Value.ValueKind == JsonValueKind.String
                    ? request.Filter.Value.GetString() ?? string.Empty
                    : request.Filter.Value.GetRawText())}");

            var filterLang = NormalizeFilterLang(request.FilterLang)
                ?? (defaultFilterLangIsText
                    ? "cql2-text"
                    : request.Filter.Value.ValueKind == JsonValueKind.String
                        ? "cql2-text"
                        : "cql2-json");
            query.Add($"filter-lang={filterLang}");
        }

        if (!string.IsNullOrWhiteSpace(request.FilterCrs))
        {
            query.Add($"filter-crs={Uri.EscapeDataString(request.FilterCrs)}");
        }

        return string.Join("&", query);
    }

    private static bool TryParseContinuationToken(string? token, out int offset)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            offset = 0;
            return true;
        }

        return StacContinuationTokens.TryParse(token, out offset);
    }

    private static Link CreatePostNextLink(string stacBase, int nextOffset)
    {
        var token = StacContinuationTokens.Prefix + nextOffset.ToString(CultureInfo.InvariantCulture);
        var body = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { ["token"] = token },
            StacJsonContext.Default.DictionaryStringObject);

        return new Link
        {
            Href = $"{stacBase}/search",
            Rel = "next",
            Type = MediaTypes.GeoJson,
            Title = "Next page",
            Method = HttpMethods.Post,
            Merge = true,
            Body = body
        };
    }

    private static bool TryRequireTenantContext(HttpContext context, Activity? activity, out IResult? error)
    {
        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        if (tenantContext is not null && tenantContext.RequireTenantId(out var tenantId, out _))
        {
            activity?.SetTag("honua.tenant_id", tenantId);
            error = null;
            return true;
        }

        error = StandardErrorHelpers.CreateForbidden(
            context,
            "Tenant context is required to search STAC items.");
        return false;
    }

    internal readonly record struct RequestedCollectionSelection(
        StacV2Lookups.ResolvedStacPublication[] Targets,
        string? AmbiguityError);

    // A numeric id names a storage layer when one has it; otherwise it falls back to a layer index held by one collection only.
    // Collections of one dataset share its number, so that number selects the one it leads to and those with the same rows.
    internal static RequestedCollectionSelection SelectRequestedCollections(
        StacV2Lookups.ResolvedStacPublication[] targets,
        ImmutableArray<string> requestedCollections)
    {
        var selected = new HashSet<StacV2Lookups.ResolvedStacPublication>();
        foreach (var requestedId in requestedCollections)
        {
            int? numericId = int.TryParse(requestedId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
            var byStorage = numericId.HasValue
                ? targets.Where(t => t.StorageLayerId == numericId.Value).ToArray()
                : [];
            var matches = byStorage.Length > 0
                ? CollectionsMeantBy(SharedLayerName.ForStorageNumber(byStorage[0].Snapshot, numericId!.Value), byStorage)
                : targets.Where(t => StacV2Lookups.MatchesCollectionId(t.Publication, requestedId, numericId)).ToArray();
            if (numericId is { } layerIndex && byStorage.Length == 0 && matches.Length > 0)
            {
                matches = CollectionsMeantBy(StacV2Lookups.LayerIndexName(matches[0].Snapshot, layerIndex), matches);
            }

            if (!numericId.HasValue && matches.Length > 0)
            {
                StacV2Lookups.EnsureNameLeadsToOneOf(matches[0].Snapshot, matches, requestedId);
                matches = StacV2Lookups.MeantByName(matches[0].Snapshot, matches, requestedId);
            }

            if (numericId.HasValue && byStorage.Length == 0
                && matches.Select(static m => m.Resource.Metadata.Id).Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                return new([], $"Collection id '{requestedId}' is a layer index shared by several services. Use the collection id listed by /stac/collections.");
            }

            selected.UnionWith(matches);
        }

        return new(targets.Where(selected.Contains).ToArray(), null);
    }

    private static StacV2Lookups.ResolvedStacPublication[] CollectionsMeantBy(
        SharedLayerName number,
        StacV2Lookups.ResolvedStacPublication[] readable)
    {
        number.EnsureDecidedFor(readable.Select(static collection => collection.Publication));
        return Array.FindAll(readable, collection => number.Means(collection.Publication));
    }
}
