// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Stac;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Stac.Models;
using Honua.Protocols.Stac.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

using Honua.Core.Abstractions.Features.Rasters.Abstractions;

namespace Honua.Protocols.Stac;

internal static class ItemEndpoints
{
    private const int Wgs84Srid = 4326;

    public static IEndpointRouteBuilder MapStacItemEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/stac/collections/{collectionId}/items", HandleGetItems)
            .WithDisplayName("STAC Items")
            .WithName("StacItems")
            .WithSummary("Get items in a STAC collection")
            .WithDescription("Lists items in a collection with optional spatial/temporal filtering")
            .WithTags("STAC")
            .Produces<StacItemCollection>(200, MediaTypes.GeoJson)
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404);

        endpoints.MapGet("/stac/collections/{collectionId}/items/{itemId}", HandleGetItem)
            .WithDisplayName("STAC Item")
            .WithName("StacItem")
            .WithSummary("Get a single STAC item")
            .WithDescription("Returns a single STAC item by ID")
            .WithTags("STAC")
            .Produces<StacItem>(200, MediaTypes.GeoJson)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(409);

        return endpoints;
    }

    private static async Task<IResult> HandleGetItems(
        string collectionId,
        HttpContext context,
        [FromQuery(Name = "limit")] string? limitText,
        [FromQuery(Name = "offset")] string? offsetText,
        [FromQuery] string? bbox,
        [FromQuery] string? datetime,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ILogger<StacEndpoints.StacEndpointsLog> logger,
        [FromServices] ICogArtifactLocator? cogArtifactLocator = null)
    {
        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.Items,
            "/stac/collections/{collectionId}/items",
            HttpMethods.Get,
            collectionId);
        if (StacQueryValidation.Validate(
            context, OgcCommonUtilities.ValidateQueryParameters(context.Request, StacConstants.AllowedQueryParameters.Items)) is { } queryError)
        {
            StacTelemetry.SetFailed(activity, "invalid_query_parameters");
            return queryError;
        }

        var (limit, offset, pagingError) = StacPagingParameters.Parse(limitText, offsetText);
        if (pagingError is not null)
        {
            StacTelemetry.SetFailed(activity, "invalid_paging_parameters");
            return StandardErrorHelpers.CreateBadRequest(context, pagingError);
        }

        StacLog.ItemsRequested(logger, collectionId, limit);

        try
        {
            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
                context,
                collectionId,
                requiredProtocol: StacProtocolConstants.ProtocolName,
                cancellationToken: cancellationToken);
            if (!validation.IsValid)
            {
                StacTelemetry.SetFailed(activity, "collection_not_found_or_forbidden");
                StacLog.CollectionNotFound(logger, collectionId);
                return validation.ErrorResult!;
            }

            var resource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, validation.Resource!, cancellationToken).ConfigureAwait(false);
            var publication = validation.Publication!;
            var snapshot = validation.Snapshot
                ?? throw new InvalidOperationException("Validated STAC metadata snapshot is unavailable.");
            var resourceSrid = resource.ReadSrid() ?? Wgs84Srid;
            var readerResolution = await StacFeatureReaderResolver.ResolveAsync(
                context,
                featureReader,
                snapshot,
                validation.Service,
                resource,
                publication,
                cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"Publication {publication.Metadata.Id} is not bound to feature storage; the STAC items handler requires a storage layer.");

            // COG artifacts and STAC item collection ids/links use the storage layer id;
            // feature reads go to readerResolution.StorageLayerId.
            var layerId = publication.LayerIndex ?? readerResolution.StorageLayerId;
            var collectionNumber = snapshot.ResolveStorageLayerId(publication, resource) ?? layerId;
            var advertisedCollectionId = StacV2Lookups.AdvertisedCollectionId(snapshot, publication, resource);

            // Reject limit < 1 with 400 to match the canonical POST /search surface
            // (SearchEndpoints), which 400s on limit < 1, so the two STAC item-listing
            // surfaces share one contract instead of this path silently clamping limit=0
            // up to 1.
            if (limit is < 1)
            {
                StacTelemetry.SetFailed(activity, "invalid_limit");
                return StandardErrorHelpers.CreateBadRequest(context, "limit must be greater than or equal to 1.");
            }

            var maxSearchLimit = StacConstants.ResolveMaxSearchLimit(context);
            var effectiveLimit = Math.Clamp(limit ?? StacConstants.DefaultSearchLimit, 1, maxSearchLimit);
            var effectiveOffset = offset ?? 0;
            var maxOffset = context.RequestServices.GetService<IOptions<Honua.Core.Configuration.LimitsOptions>>()?.Value.Query.MaxOffset
                ?? 1_000_000;
            if (effectiveOffset > maxOffset)
            {
                StacTelemetry.SetFailed(activity, "offset_limit_exceeded");
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"offset ({effectiveOffset.ToString(CultureInfo.InvariantCulture)}) exceeds the maximum supported offset of {maxOffset.ToString(CultureInfo.InvariantCulture)}.");
            }

            var query = new FeatureQuery
            {
                Limit = effectiveLimit,
                Offset = effectiveOffset > 0 ? effectiveOffset : null,
                SpatialReferenceSrid = resourceSrid,
                OutputSrid = Wgs84Srid
            };

            if (!string.IsNullOrWhiteSpace(bbox))
            {
                var spatialFilter = StacFilterHelpers.ParseBbox(bbox);
                if (spatialFilter is null)
                {
                    StacTelemetry.SetFailed(activity, "invalid_bbox");
                    return StandardErrorHelpers.CreateBadRequest(context, "Invalid bbox parameter.");
                }
                query = query with { SpatialFilter = spatialFilter };
            }

            var hasResolvableDatetime = true;
            if (!string.IsNullOrWhiteSpace(datetime))
            {
                if (!StacFilterHelpers.IsValidDatetimeSyntax(datetime))
                {
                    StacTelemetry.SetFailed(activity, "invalid_datetime");
                    return StandardErrorHelpers.CreateBadRequest(context, "Invalid datetime parameter.");
                }

                var temporalFilter = StacFilterHelpers.ParseDatetime(datetime, resource);
                hasResolvableDatetime = temporalFilter is not null;
                if (temporalFilter is not null)
                {
                    query = query with { TemporalFilter = temporalFilter };
                }
            }

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var omitCount = context.RequestServices.GetRequiredService<IOptions<StacOptions>>().Value.NumberMatchedPolicy
                == StacNumberMatchedPolicy.OmitWhenExpensive;
            using var layerScope = LayerDefinitionFilterScope.Push(publication);
            var result = hasResolvableDatetime ? await StacPageReader.ReadAsync(
                readerResolution.Reader,
                readerResolution.StorageLayerId,
                query,
                omitCount,
                cancellationToken) : PagedQueryResult<Feature>.Create([], totalCount: omitCount ? null : 0);

            var cogArtifact = cogArtifactLocator is null
                ? null
                : await cogArtifactLocator.TryResolveAsync(collectionNumber, cancellationToken)
                    .ConfigureAwait(false);
            var mappingContext = new StacMappingService.StacItemMappingContext(new StacMappingService.StacItemMappingOptions
            {
                Resource = resource,
                Publication = publication,
                CollectionId = advertisedCollectionId,
                BaseUrl = baseUrl,
                GeometrySrid = Wgs84Srid,
                CogArtifact = cogArtifact
            });
            var itemBuilder = ImmutableArray.CreateBuilder<StacItem>(result.Items.Length);
            foreach (var f in result.Items)
            {
                itemBuilder.Add(StacMappingService.MapFeatureToItem(f, mappingContext));
            }
            var items = itemBuilder.MoveToImmutable();

            var stacBase = $"{baseUrl}/stac";
            var collectionSegment = Uri.EscapeDataString(collectionId);
            var itemsPath = $"{stacBase}/collections/{collectionSegment}/items";
            var requestedItemsUrl = $"{baseUrl}{context.Request.Path}{context.Request.QueryString}";
            var collectionTitle = StacMappingService.ResolveDisplayName(publication, resource, advertisedCollectionId);
            var linksBuilder = ImmutableArray.CreateBuilder<Link>();
            linksBuilder.Add(Link.Create(
                href: requestedItemsUrl,
                rel: RelationTypes.Self,
                type: MediaTypes.GeoJson,
                title: "Items"));
            linksBuilder.Add(Link.Create(
                href: $"{stacBase}/collections/{collectionSegment}",
                rel: RelationTypes.Collection,
                type: MediaTypes.Json,
                title: collectionTitle));
            linksBuilder.Add(Link.Create(
                href: stacBase,
                rel: StacConstants.StacRelations.Root,
                type: MediaTypes.Json,
                title: "STAC Catalog"));

            var nextOffset = effectiveOffset + items.Length;
            if (result.HasMoreResults)
            {
                linksBuilder.Add(Link.Create(
                    href: $"{itemsPath}?{BuildItemsFilterQuery(effectiveLimit, nextOffset, bbox, datetime)}",
                    rel: "next",
                    type: MediaTypes.GeoJson,
                    title: "Next page"));
            }

            var response = new StacItemCollection
            {
                Features = items,
                Links = linksBuilder.ToImmutable(),
                NumberReturned = items.Length,
                NumberMatched = result.TotalCount,
                Context = new StacSearchContext
                {
                    Returned = items.Length,
                    Matched = result.TotalCount,
                    Limit = effectiveLimit
                }
            };

            StacLog.ItemsReturned(logger, items.Length, collectionId);
            StacTelemetry.SetResultCount(activity, items.Length, result.TotalCount);
            return Results.Json(response, StacJsonContext.Default.StacItemCollection, MediaTypes.GeoJson);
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
                context, ex, "An error occurred while retrieving STAC items.");
        }
    }

    private static async Task<IResult> HandleGetItem(
        string collectionId,
        string itemId,
        HttpContext context,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ILogger<StacEndpoints.StacEndpointsLog> logger,
        [FromServices] ICogArtifactLocator? cogArtifactLocator = null)
    {
        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.Item,
            "/stac/collections/{collectionId}/items/{itemId}",
            HttpMethods.Get,
            collectionId,
            itemId);
        StacLog.ItemRequested(logger, collectionId, itemId);

        if (StacQueryValidation.Validate(
            context, OgcCommonUtilities.ValidateQueryParameters(context.Request, StacConstants.AllowedQueryParameters.Catalog)) is { } queryError)
        {
            StacTelemetry.SetFailed(activity, "invalid_query_parameters");
            return queryError;
        }

        try
        {
            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
                context,
                collectionId,
                requiredProtocol: StacProtocolConstants.ProtocolName,
                cancellationToken: cancellationToken);
            if (!validation.IsValid)
            {
                StacTelemetry.SetFailed(activity, "collection_not_found_or_forbidden");
                StacLog.CollectionNotFound(logger, collectionId);
                return validation.ErrorResult!;
            }

            var resource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, validation.Resource!, cancellationToken).ConfigureAwait(false);
            var publication = validation.Publication!;
            var snapshot = validation.Snapshot
                ?? throw new InvalidOperationException("Validated STAC metadata snapshot is unavailable.");
            var resourceSrid = resource.ReadSrid() ?? Wgs84Srid;
            var readerResolution = await StacFeatureReaderResolver.ResolveAsync(
                context,
                featureReader,
                snapshot,
                validation.Service,
                resource,
                publication,
                cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"Publication {publication.Metadata.Id} is not bound to feature storage; the STAC item handler requires a storage layer.");

            // COG artifacts and STAC item collection ids/links use the storage layer id;
            // feature reads go to readerResolution.StorageLayerId.
            var layerId = publication.LayerIndex ?? readerResolution.StorageLayerId;
            var collectionNumber = snapshot.ResolveStorageLayerId(publication, resource) ?? layerId;
            var advertisedCollectionId = StacV2Lookups.AdvertisedCollectionId(snapshot, publication, resource);

            var isStorageBound = !string.IsNullOrEmpty(publication.StorageBindingId);
            var hasNumericItemId = long.TryParse(
                itemId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var objectId);
            Feature? feature;
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
            if (isStorageBound)
            {
                feature = await TryGetBoundFeatureByCanonicalItemIdAsync(
                    readerResolution.Reader,
                    readerResolution.StorageLayerId,
                    resourceSrid,
                    resource,
                    itemId,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                feature = await TryGetFeatureByCanonicalItemIdAsync(
                    readerResolution.Reader,
                    readerResolution.StorageLayerId,
                    resourceSrid,
                    resource,
                    itemId,
                    cancellationToken);
                if (feature is null && hasNumericItemId)
                {
                    feature = await TryGetFeatureByObjectIdAsStacAsync(
                        readerResolution.Reader,
                        readerResolution.StorageLayerId,
                        resourceSrid,
                        objectId,
                        cancellationToken);
                }
            }

            if (feature is null && isStorageBound && hasNumericItemId)
            {
                feature = await TryGetFeatureByObjectIdAsStacAsync(
                    readerResolution.Reader,
                    readerResolution.StorageLayerId,
                    resourceSrid,
                    objectId,
                    cancellationToken);
            }

            if (feature is { } resolvedFeature &&
                !string.Equals(
                    StacMappingService.ResolveItemId(resolvedFeature, resource),
                    itemId,
                    StringComparison.Ordinal))
            {
                feature = null;
            }

            if (feature is null)
            {
                StacTelemetry.SetFailed(activity, "item_not_found");
                StacLog.ItemNotFound(logger, collectionId, itemId);
                return StandardErrorHelpers.CreateNotFound(context, $"Item '{itemId}' not found in collection '{collectionId}'.");
            }

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var cogArtifact = cogArtifactLocator is null
                ? null
                : await cogArtifactLocator.TryResolveAsync(collectionNumber, cancellationToken).ConfigureAwait(false);
            var item = StacMappingService.MapFeatureToItem(feature.Value, resource, publication,
                advertisedCollectionId, baseUrl, geometrySrid: Wgs84Srid, cogArtifact: cogArtifact);

            StacTelemetry.SetResultCount(activity, 1);
            return Results.Json(item, StacJsonContext.Default.StacItem, MediaTypes.GeoJson);
        }
        catch (StacItemIdConflictException ex)
        {
            StacTelemetry.RecordException(activity, ex);
            StacLog.OperationFailed(logger, ex);
            return StandardErrorHelpers.CreateConflict(
                context, "The requested STAC item id is not unique.");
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
                context, ex, "An error occurred while retrieving the STAC item.");
        }
    }

    private static string BuildItemsFilterQuery(int limit, int offset, string? bbox, string? datetime)
    {
        var query = $"limit={limit}&offset={offset}";
        if (!string.IsNullOrWhiteSpace(bbox))
            query += $"&bbox={Uri.EscapeDataString(bbox)}";
        if (!string.IsNullOrWhiteSpace(datetime))
            query += $"&datetime={Uri.EscapeDataString(datetime)}";
        return query;
    }

    [RequiresPublishedLayerScope]
    private static async Task<Feature?> TryGetFeatureByCanonicalItemIdAsync(
        IFeatureReader featureReader,
        int layerId,
        int layerSrid,
        MetadataV2Object resource,
        string itemId,
        CancellationToken cancellationToken)
    {
        // Limit the id scan to a small upper-bound so that non-unique id columns (or providers
        // that ignore SqlFilter) cannot produce an unbounded result set followed by N+1 per-id
        // feature fetches on a public read endpoint.
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment(
                StacItemIdWhereBuilder.BuildUnboundAttributePredicate(resource),
                [itemId]),
            Limit = 50
        };

        var objectIds = await featureReader.QueryObjectIdsAsync(layerId, query, cancellationToken);
        Feature? bestMatch = null;
        var bestRank = int.MaxValue;

        foreach (var objectId in objectIds)
        {
            var feature = await TryGetFeatureByObjectIdAsStacAsync(
                featureReader,
                layerId,
                layerSrid,
                objectId,
                cancellationToken);
            var matchRank = GetCanonicalItemMatchRank(feature, itemId, resource);
            if (!matchRank.HasValue)
            {
                continue;
            }

            if (matchRank.Value < bestRank)
            {
                bestMatch = feature;
                bestRank = matchRank.Value;

                if (bestRank == 0)
                {
                    break;
                }
            }
        }

        return bestMatch;
    }

    [RequiresPublishedLayerScope]
    private static async Task<Feature?> TryGetBoundFeatureByCanonicalItemIdAsync(
        IFeatureReader featureReader,
        int storageLayerId,
        int layerSrid,
        MetadataV2Object resource,
        string itemId,
        CancellationToken cancellationToken)
    {
        var candidates = await StacBoundItemQueryExecutor.QueryAsync(
            featureReader,
            storageLayerId,
            resource,
            new FeatureQuery
            {
                SpatialReferenceSrid = layerSrid,
                OutputSrid = Wgs84Srid
            },
            [itemId],
            candidateFilter: null,
            cancellationToken).ConfigureAwait(false);
        foreach (var candidate in candidates)
        {
            return candidate;
        }

        return null;
    }

    [RequiresPublishedLayerScope]
    private static async Task<Feature?> TryGetFeatureByObjectIdAsStacAsync(
        IFeatureReader featureReader,
        int layerId,
        int layerSrid,
        long objectId,
        CancellationToken cancellationToken)
    {
        var query = new FeatureQuery
        {
            ObjectIds = ImmutableArray.Create(objectId),
            SpatialReferenceSrid = layerSrid,
            OutputSrid = Wgs84Srid,
            Limit = 1
        };

        var result = await featureReader.QueryAsync(layerId, query, cancellationToken);
        foreach (var feature in result.Features)
        {
            return feature;
        }

        return null;
    }

    private static int? GetCanonicalItemMatchRank(Feature? feature, string itemId, MetadataV2Object resource)
    {
        if (feature is not { } resolvedFeature ||
            !string.Equals(
                StacMappingService.ResolveItemId(resolvedFeature, resource),
                itemId,
                StringComparison.Ordinal))
        {
            return null;
        }

        var attributes = resolvedFeature.Attributes;
        var source = StacItemIdentity.Resolve(resource);
        if (source.IsDeclaredIdentity &&
            source.Field is { } declared &&
            AttributeTextEquals(attributes, declared.Name, itemId))
        {
            return 0;
        }

        var keys = ImmutableArray.Create("stac_id", "item_id", "id");
        for (var index = 0; index < keys.Length; index++)
        {
            var key = keys[index];
            if (!attributes.TryGetValue(key, out var value) || value is null)
            {
                continue;
            }

            if (AttributeTextEquals(attributes, key, itemId))
            {
                return index + 1;
            }
        }

        // ResolveItemId already matched, including an object-id fallback for a blank
        // declared identity. Keep the row.
        return keys.Length;
    }

    private static bool AttributeTextEquals(
        ImmutableDictionary<string, object?> attributes,
        string name,
        string itemId)
    {
        if (!attributes.TryGetValue(name, out var value) || value is null)
        {
            return false;
        }

        return string.Equals(
            Convert.ToString(value, CultureInfo.InvariantCulture),
            itemId,
            StringComparison.Ordinal);
    }
}
