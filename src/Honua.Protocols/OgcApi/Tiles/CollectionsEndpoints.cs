// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Ogc.Api.Tiles;

internal static class CollectionsEndpoints
{
    private const string OgcApiTilesProtocol = ServiceProtocols.OgcApiTiles;

    public static IEndpointRouteBuilder MapCollectionsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/ogc/tiles/collections", HandleGetCollections)
            .WithDisplayName("OGC API Tiles Collections")
            .WithName("OgcTilesCollections")
            .WithSummary("Get OGC API Tiles collections")
            .WithDescription("Lists all available collections with tile links")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesCollections")
            .Produces<Collections>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(406);

        endpoints.MapGet("/ogc/tiles/collections/{collectionId}", HandleGetCollection)
            .WithDisplayName("OGC API Tiles Collection")
            .WithName("OgcTilesCollection")
            .WithSummary("Get OGC API Tiles collection metadata")
            .WithDescription("Gets collection metadata with tile links")
            .WithTags("OGC API Tiles")
            .CacheOutput("OgcTilesCollection")
            .Produces<CollectionInfo>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(406);

        return endpoints;
    }

    private static async Task<IResult> HandleGetCollections(
        HttpContext context,
        string? f,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ICoordinateTransformService coordinateTransformService,
        [FromServices] ICrsRegistry crsRegistry,
        [FromServices] ILogger<OgcTilesCollectionsLog> logger)
    {
        var request = context.Request;
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        try
        {
            var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcTilesUtilities.AllowedQueryParameters.Metadata);
            if (validationError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            var cancellationToken = OgcTilesUtilities.GetTimeoutAwareCancellationToken(context);
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

            var visibility = await CollectVisibleCollectionsAsync(
                context, snapshot, cancellationToken).ConfigureAwait(false);
            var visible = visibility.Visible;

            if (visible.Length == 0)
            {
                if (visibility.TotalPublications == 0)
                {
                    return StandardErrorHelpers.CreateNotFound(context, "No collections are available.");
                }

                if (visibility.HasDenied)
                {
                    return visibility.RequiresAuth
                        ? StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage)
                        : StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
                }

                return StandardErrorHelpers.CreateNotFound(context, "No collections are available.");
            }

            var collections = new CollectionInfo?[visible.Length];
            var listingDependencies = new CollectionListingDependencies
            {
                Snapshot = snapshot,
                Context = context,
                FeatureReader = featureReader,
                CoordinateTransformService = coordinateTransformService,
                CrsRegistry = crsRegistry,
                Logger = logger
            };
            await Parallel.ForEachAsync(
                visible.Select((entry, index) => (entry, index)),
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = Math.Min(visible.Length, 8)
                },
                async (item, token) =>
                {
                    collections[item.index] = await TryCreateCollectionForListingAsync(
                        item.entry,
                        listingDependencies,
                        token).ConfigureAwait(false);
                });

            var availableCollections = collections
                .Where(static collection => collection is not null)
                .Select(static collection => collection!)
                .ToImmutableArray();

            var links = OgcCommonUtilities.BuildFormatLinks(
                    request,
                    $"{baseUrl}/ogc/tiles/collections",
                    outputFormat,
                    OgcCommonUtilities.MetadataFormats,
                    "Collections")
                .ToBuilder();

            links.Add(Link.Create(
                href: $"{baseUrl}/ogc/tiles",
                rel: "parent",
                type: MediaTypes.Json,
                title: "Landing page"));

            var response = new Collections
            {
                CollectionList = availableCollections,
                Links = links.ToImmutable()
            };

            return OgcCommonUtilities.FormatMetadataResponse(response, OgcTilesJsonContext.Default.Collections, outputFormat, "Collections");
        }
        catch (OperationCanceledException)
            when (OgcTilesUtilities.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException && !ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            OgcTilesCollectionsEndpointLogging.LogCollectionsQueryFailed(logger, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving collections.");
        }
    }

    private readonly record struct CollectionVisibilityEntry(
        MetadataV2Layer Publication,
        MetadataV2Service Service,
        MetadataV2Object Resource);

    private readonly record struct CollectionVisibilityResult
    {
        public required CollectionVisibilityEntry[] Visible { get; init; }
        public required bool HasDenied { get; init; }
        public required bool RequiresAuth { get; init; }
        public required int TotalPublications { get; init; }
    }

    private readonly record struct CollectionLookupContext(
        HttpContext HttpContext,
        MetadataV2GraphSnapshot Snapshot,
        CancellationToken CancellationToken);

    private static async Task<CollectionVisibilityResult> CollectVisibleCollectionsAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var byView = new Dictionary<(string DatasetId, string Filters), CollectionVisibilityEntry>();
        var requiresAuth = false;
        var hasDenied = false;
        var totalPublications = snapshot.Graph.Publications.Count(snapshot.IsAdvertisedAndRoutable);
        var lookup = new CollectionLookupContext(context, snapshot, cancellationToken);

        foreach (var publication in snapshot.Graph.Publications)
        {
            var (entry, denied, authRequired) = await EvaluateCollectionPublicationAsync(
                lookup, publication).ConfigureAwait(false);
            hasDenied |= denied;
            requiresAuth |= authRequired;
            if (entry is not { } visibleEntry)
            {
                continue;
            }

            var view = LayerReadSecurityTarget.ViewOf(snapshot, visibleEntry.Resource, publication);
            if (!byView.TryGetValue(view, out var existing) || (publication.IsPrimary && !existing.Publication.IsPrimary))
            {
                byView[view] = visibleEntry;
            }
        }

        var visible = byView.Values
            .OrderBy(t => snapshot.ResolveStorageLayerId(t.Publication) ?? int.MaxValue)
            .ToArray();
        return new CollectionVisibilityResult
        {
            Visible = visible,
            HasDenied = hasDenied,
            RequiresAuth = requiresAuth,
            TotalPublications = totalPublications,
        };
    }

    private static async Task<(CollectionVisibilityEntry? Entry, bool HasDenied, bool RequiresAuth)>
        EvaluateCollectionPublicationAsync(
            CollectionLookupContext lookup,
            MetadataV2Layer publication)
    {
        if (!lookup.Snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) ||
            !ServiceProtocols.IsProtocolEnabled(service, publication, OgcApiTilesProtocol) ||
            !lookup.Snapshot.IsAdvertisedAndRoutable(publication))
        {
            return (null, false, false);
        }

        var resource = lookup.Snapshot.ResolveResource(publication)!;
        if (!TenantScopeHelpers.IsPublicationVisible(lookup.HttpContext, publication, resource, service))
        {
            return (null, false, false);
        }

        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            lookup.HttpContext, resource, service, AuthorizationOperation.Query, lookup.CancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            return (null, true, decision.RequiresAuthentication);
        }

        if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                lookup.HttpContext, resource, lookup.CancellationToken).ConfigureAwait(false) is not { } callerResource)
        {
            return (null, true, false);
        }

        return (new CollectionVisibilityEntry(publication, service, callerResource), false, false);
    }

    private static async Task<IResult> HandleGetCollection(
        string collectionId,
        HttpContext context,
        string? f,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ICoordinateTransformService coordinateTransformService,
        [FromServices] ICrsRegistry crsRegistry,
        [FromServices] ILogger<OgcTilesCollectionsLog> logger)
    {
        var request = context.Request;
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        try
        {
            var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcTilesUtilities.AllowedQueryParameters.Metadata);
            if (validationError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            var cancellationToken = OgcTilesUtilities.GetTimeoutAwareCancellationToken(context);
            var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
                context,
                collectionId,
                requiredProtocol: OgcApiTilesProtocol,
                preferExactPublicationId: true,
                preferAdvertisedCollectionId: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                return validation.ErrorResult!;
            }

            var resource = await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, validation.Resource!, cancellationToken).ConfigureAwait(false);
            var publication = validation.Publication!;
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

            var collection = await CreateCollectionAsync(
                resource,
                publication,
                snapshot,
                context,
                featureReader,
                coordinateTransformService,
                crsRegistry,
                cancellationToken);
            var encodedCollectionId = Uri.EscapeDataString(collectionId);
            var basePath = $"{baseUrl}/ogc/tiles/collections/{encodedCollectionId}";
            var selfHref = $"{basePath}{request.QueryString}";
            var updatedLinks = collection.Links.Select(link =>
                    string.Equals(link.Rel, RelationTypes.Self, StringComparison.OrdinalIgnoreCase)
                        ? link with { Href = selfHref, Type = outputFormat }
                        : link)
                .ToImmutableArray();

            updatedLinks = OgcCommonUtilities.AddAlternateLinks(updatedLinks, request, basePath, outputFormat, OgcCommonUtilities.MetadataFormats);
            collection = collection with { Links = updatedLinks };

            return OgcCommonUtilities.FormatMetadataResponse(
                collection,
                OgcTilesJsonContext.Default.CollectionInfo,
                outputFormat,
                collection.Title ?? collection.Id);
        }
        catch (OperationCanceledException)
            when (OgcTilesUtilities.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (Exception ex) when (ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcTilesCollectionsEndpointLogging.LogCollectionQueryFailed(logger, collectionId, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the collection.");
        }
    }

    private static async Task<CollectionInfo> CreateCollectionAsync(
        MetadataV2Object resource,
        MetadataV2Layer publication,
        MetadataV2GraphSnapshot snapshot,
        HttpContext context,
        IFeatureReader featureReader,
        ICoordinateTransformService coordinateTransformService,
        ICrsRegistry crsRegistry,
        CancellationToken cancellationToken)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var collectionId = LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, resource)
            ?? resource.Metadata.Name;
        var displayName = DescriptiveMetadataResolver.DatasetTitle(resource, publication) ?? resource.Metadata.Name;
        var escapedCollectionId = Uri.EscapeDataString(collectionId);

        var collectionLinks = ImmutableArray.Create(
            Link.Create(
                href: $"{baseUrl}/ogc/tiles/collections/{escapedCollectionId}",
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: displayName
            ),
            Link.Create(
                href: $"{baseUrl}/ogc/features/collections/{escapedCollectionId}/items",
                rel: RelationTypes.Items,
                type: MediaTypes.GeoJson,
                title: "Items"
            ),
            Link.Create(
                href: $"{baseUrl}/ogc/features/collections/{escapedCollectionId}/items",
                rel: RelationTypes.Data,
                type: MediaTypes.GeoJson,
                title: "Data"
            ),
            Link.Create(
                href: $"{baseUrl}/ogc/tiles/collections/{escapedCollectionId}/tiles",
                rel: RelationTypes.TilesetsVector,
                type: MediaTypes.Json,
                title: "Vector tilesets"
            ),
            Link.Create(
                href: $"{baseUrl}/ogc/tiles/collections",
                rel: "parent",
                type: MediaTypes.Json,
                title: "Collections"
            )
        );

        SpatialExtent? spatialExtent = null;
        var bbox = resource.ReadBbox();
        if (bbox is not null)
        {
            var srid = resource.ReadSrid() ?? 4326;
            var transformedExtent = await OgcExtentTransformer.TryTransformExtentToCrs84Async(
                bbox.West,
                bbox.South,
                bbox.East,
                bbox.North,
                srid,
                coordinateTransformService,
                cancellationToken);

            if (transformedExtent.HasValue)
            {
                var maxZoom = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles.MaxTileZoom;
                var extent = TileExtent.ExpandDegenerateAxes(transformedExtent.Value, maxZoom);
                spatialExtent = new SpatialExtent
                {
                    BoundingBox = ImmutableArray.Create(ImmutableArray.Create(
                        extent.MinLon,
                        extent.MinLat,
                        extent.MaxLon,
                        extent.MaxLat)),
                    Crs = OgcFeaturesUtilities.Crs84Uri
                };
            }
        }

        TemporalExtent? temporalExtent = null;
        var storageLayerId = snapshot.ResolveStorageLayerId(publication);
        if (storageLayerId.HasValue)
        {
            var layerReader = snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
                ? await LayerFeatureReaders.ResolveSourceAsync(
                    context.RequestServices,
                    new MetadataV2ServiceLayerTriple(service, publication, resource) { StorageLayerId = storageLayerId, Snapshot = snapshot },
                    cancellationToken).ConfigureAwait(false)
                : null;
            using var layerScope = LayerDefinitionFilterScope.Push(publication);
            var logger = context.RequestServices.GetService<ILoggerFactory>()
                ?.CreateLogger("Honua.Protocols.OgcApi.Tiles.CollectionsEndpoints");
            temporalExtent = await OgcQueryablesUtilities.BuildTemporalExtentAsync(
                new OgcQueryablesUtilities.TemporalExtentRead
                {
                    Resource = resource,
                    LayerIndex = storageLayerId.Value,
                    FeatureReader = layerReader ?? featureReader,
                    Logger = logger
                },
                cancellationToken).ConfigureAwait(false);
        }

        var collectionExtent = spatialExtent == null && temporalExtent == null
            ? null
            : new Extent
            {
                Spatial = spatialExtent,
                Temporal = temporalExtent
            };

        CrsDefinition? storageCrsDefinition = null;
        var resourceSrid = resource.ReadSrid();
        if (resourceSrid.HasValue)
        {
            storageCrsDefinition = await crsRegistry.ResolveAsync(
                resourceSrid.Value.ToOgcCrs(),
                cancellationToken);
        }
        var supportedCrs = await OgcFeaturesUtilities.GetSupportedCrsUrisAsync(
            resource,
            crsRegistry,
            cancellationToken);

        return new CollectionInfo
        {
            Id = collectionId,
            Title = displayName,
            Description = DescriptiveMetadataResolver.DatasetDescription(resource, publication),
            Links = collectionLinks,
            Extent = collectionExtent,
            Crs = supportedCrs,
            StorageCrs = storageCrsDefinition?.Uri
        };
    }

    private sealed record CollectionListingDependencies
    {
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public required HttpContext Context { get; init; }
        public required IFeatureReader FeatureReader { get; init; }
        public required ICoordinateTransformService CoordinateTransformService { get; init; }
        public required ICrsRegistry CrsRegistry { get; init; }
        public required ILogger Logger { get; init; }
    }

    private static async Task<CollectionInfo?> TryCreateCollectionForListingAsync(
        CollectionVisibilityEntry entry,
        CollectionListingDependencies dependencies,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CreateCollectionAsync(
                entry.Resource,
                entry.Publication,
                dependencies.Snapshot,
                dependencies.Context,
                dependencies.FeatureReader,
                dependencies.CoordinateTransformService,
                dependencies.CrsRegistry,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnavailableCollectionSource(ex, cancellationToken))
        {
            var collectionId = entry.Publication.ServiceLocalId ?? entry.Resource.Metadata.Name;
            OgcTilesCollectionsEndpointLogging.LogCollectionSourceUnavailable(dependencies.Logger, collectionId, ex);
            return null;
        }
    }

    private static bool IsUnavailableCollectionSource(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DataConnectionInactiveException
                or SourceSchemaDriftException
                or DbException { SqlState: "42P01" or "3F000" })
            {
                return true;
            }
        }

        return false;
    }

}

internal static partial class OgcTilesCollectionsEndpointLogging
{
    [LoggerMessage(EventId = 5301, Level = LogLevel.Error,
        Message = "Failed to retrieve OGC Tiles collections.")]
    public static partial void LogCollectionsQueryFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5302, Level = LogLevel.Error,
        Message = "Failed to retrieve OGC Tiles collection {CollectionId}.")]
    public static partial void LogCollectionQueryFailed(ILogger logger, string collectionId, Exception exception);

    [LoggerMessage(EventId = 5303, Level = LogLevel.Warning,
        Message = "Skipping OGC Tiles collection {CollectionId} because its data source is unavailable.")]
    public static partial void LogCollectionSourceUnavailable(ILogger logger, string collectionId, Exception exception);
}

internal sealed class OgcTilesCollectionsLog
{
}
