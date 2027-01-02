// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.Ogc.Api.Features;

internal static class CollectionsEndpoints
{
    private const string OgcFeaturesProtocolName = "OgcFeatures";
    private const string OgcApiMapsProtocolName = "OGC-API-Maps";
    private const string OgcApiTilesProtocolName = "OGC-API-Tiles";

    private static readonly IReadOnlyDictionary<string, string> _queryablesFormatParameters =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["json"] = MediaTypes.Json,
            ["html"] = MediaTypes.Html,
            ["schemajson"] = MediaTypes.SchemaJson,
            ["schema+json"] = MediaTypes.SchemaJson
        };

    private static readonly string[] _queryablesSupportedMediaTypes =
    [
        MediaTypes.SchemaJson,
        MediaTypes.Json,
        MediaTypes.Html
    ];

    public static IEndpointRouteBuilder MapCollectionsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/ogc/features/collections", HandleGetCollections)
            .WithDisplayName("OGC API Features Collections")
            .WithName("CollectionInfos")
            .WithSummary("Get OGC API Features collections")
            .WithDescription("Lists all available feature collections")
            .WithTags("OGC API Features")
            .CacheOutput("OgcCollections")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<Collections>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(404);

        endpoints.MapGet("/ogc/features/collections/{collectionId}", HandleGetCollection)
            .WithDisplayName("OGC API Features Collection")
            .WithName("CollectionInfo")
            .WithSummary("Get OGC API Features collection metadata")
            .WithDescription("Get detailed metadata for a specific collection")
            .WithTags("OGC API Features")
            .CacheOutput("OgcCollection")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<CollectionInfo>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(404);

        endpoints.MapGet("/ogc/features/collections/{collectionId}/queryables", HandleGetQueryables)
            .WithDisplayName("OGC API Features Queryables")
            .WithName("Queryables")
            .WithSummary("Get OGC API Features queryables schema")
            .WithDescription("Get the schema for queryable properties of a collection")
            .WithTags("OGC API Features")
            .CacheOutput("OgcQueryables")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<QueryablesSchema>(200, MediaTypes.Json)
            .Produces<QueryablesSchema>(200, MediaTypes.SchemaJson)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(404);

        return endpoints;
    }

    private static async Task<IResult> HandleGetCollections(
        HttpContext context,
        string? f,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ICrsRegistry crsRegistry,
        [FromServices] ICoordinateTransformService coordinateTransformService,
        [FromServices] ILogger<OgcFeaturesEndpoints.OgcFeaturesEndpointsLog> logger)
    {
        var request = context.Request;
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        OgcFeaturesLog.CollectionsRequested(logger);

        try
        {
            var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcFeaturesUtilities.AllowedQueryParameters.Metadata);
            if (validationError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

            // Walk OGC API Features publications: each is a (resource, service) pair gated
            // on protocol enablement + access policy. Enforce the canonical-service
            // boundary: a resource only appears here through its IsPrimary publication —
            // showing a layer only because the caller has access to a secondary, non-
            // canonical publication leaks the canonical boundary (see
            // OgcServiceBoundaryTests.GetCollections_WithSharedLayerInSecondaryService_DoesNotLeakCanonicalBoundary).
            // First pass: discover the canonical (IsPrimary) OgcFeatures publication per resource.
            var canonicalByResource = new Dictionary<string, (MetadataV2Layer Publication, MetadataV2Service Service)>(StringComparer.OrdinalIgnoreCase);
            foreach (var publication in snapshot.Graph.Publications)
            {
                if (!publication.IsPrimary)
                {
                    continue;
                }
                if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
                {
                    continue;
                }
                if (!ServiceProtocols.IsProtocolEnabled(service, publication, OgcFeaturesProtocolName))
                {
                    continue;
                }
                var resource = snapshot.ResolveResource(publication);
                if (!snapshot.IsRoutable(publication))
                {
                    continue;
                }
                if (!TenantScopeHelpers.IsPublicationVisible(context, publication, resource!, service))
                {
                    continue;
                }
                canonicalByResource[resource!.Metadata.Id] = (publication, service);
            }

            var publicationsByResource = new Dictionary<string, (MetadataV2Layer Publication, MetadataV2Service Service, MetadataV2Object Resource)>(StringComparer.OrdinalIgnoreCase);
            foreach (var publication in snapshot.Graph.Publications)
            {
                if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
                {
                    continue;
                }
                if (!ServiceProtocols.IsProtocolEnabled(service, publication, OgcFeaturesProtocolName))
                {
                    continue;
                }
                var resource = snapshot.ResolveResource(publication);
                if (!snapshot.IsAdvertisedAndRoutable(publication))
                {
                    continue;
                }
                if (!TenantScopeHelpers.IsPublicationVisible(context, publication, resource!, service))
                {
                    continue;
                }
                if (!await AccessPolicyHelpers.IsResourceAccessibleAsync(
                        context, resource!, service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                // Canonical-boundary enforcement: when a resource has an IsPrimary
                // publication, only surface the layer if the caller can read THAT
                // canonical publication. Otherwise hide it (the resource may also be
                // exposed via a secondary service the caller has access to, but
                // surfacing it there would leak across canonical boundaries).
                if (canonicalByResource.TryGetValue(resource!.Metadata.Id, out var canonical))
                {
                    if (!canonical.Publication.IsAdvertised()
                        || !await AccessPolicyHelpers.IsResourceAccessibleAsync(
                            context, resource!, canonical.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                    if (!publicationsByResource.ContainsKey(resource!.Metadata.Id))
                    {
                        publicationsByResource[resource.Metadata.Id] = (canonical.Publication, canonical.Service, resource!);
                    }
                    continue;
                }

                // No canonical publication exists for this resource — first match wins.
                if (!publicationsByResource.ContainsKey(resource!.Metadata.Id))
                {
                    publicationsByResource[resource.Metadata.Id] = (publication, service, resource!);
                }
            }

            var visiblePublications = new List<(MetadataV2Layer Publication, MetadataV2Service Service, MetadataV2Object Resource)>();
            foreach (var (visiblePublication, visibleService, visibleResource) in publicationsByResource.Values)
            {
                if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                        context, visibleResource, cancellationToken).ConfigureAwait(false) is { } callerResource)
                {
                    visiblePublications.Add((visiblePublication, visibleService, callerResource));
                }
            }

            var editableByPublicationId = await CollectionEditability.ResolveMapAsync(
                context, visiblePublications, cancellationToken).ConfigureAwait(false);

            var listedCount = visiblePublications.Count;
            var result = await CollectionsCacheHelper.FormatCollectionsResponseAsync(
                context,
                outputFormat,
                new CollectionsResponseFormatArgs
                {
                    CacheKey = CollectionsCacheHelper.BuildCollectionsKey(
                        snapshot, context, new OgcCollectionsKeyScope(visiblePublications, editableByPublicationId)),
                    BuildAsync = async () =>
                    {
                        var payload = await BuildCollectionsPayloadAsync(new CollectionsBuildArgs
                        {
                            Request = request,
                            BaseUrl = baseUrl,
                            OutputFormat = outputFormat,
                            VisiblePublications = visiblePublications,
                            EditableByPublicationId = editableByPublicationId,
                            Snapshot = snapshot,
                            FeatureReader = featureReader,
                            CrsRegistry = crsRegistry,
                            CoordinateTransformService = coordinateTransformService,
                            CancellationToken = cancellationToken
                        }).ConfigureAwait(false);
                        listedCount = payload.CollectionList.Length;
                        return payload;
                    }
                }).ConfigureAwait(false);
            OgcFeaturesLog.CollectionsReturned(logger, listedCount);
            return result;
        }
        catch (OperationCanceledException)
            when (TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            // Note: Using static reference to logging from main endpoints class
            CollectionsEndpointLogging.LogInvalidCollectionsRequest(logger, ex);
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid request parameters.");
        }
        catch (InvalidOperationException ex)
        {
            CollectionsEndpointLogging.LogCollectionsQueryFailed(logger, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving collections.");
        }
        catch (ResourceAccessDeniedException ex)
        {
            CollectionsEndpointLogging.LogCollectionsQueryFailed(logger, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure not already handled by the specific catches above must map
        // to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException && !ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            CollectionsEndpointLogging.LogCollectionsQueryFailed(logger, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving collections.");
        }
    }

    private static async Task<IResult> HandleGetCollection(
        string collectionId,
        HttpContext context,
        string? f,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ICrsRegistry crsRegistry,
        [FromServices] ICoordinateTransformService coordinateTransformService,
        [FromServices] ILogger<OgcFeaturesEndpoints.OgcFeaturesEndpointsLog> logger)
    {
        var request = context.Request;
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        try
        {
            var validationError = OgcCommonUtilities.ValidateQueryParameters(request, OgcFeaturesUtilities.AllowedQueryParameters.Metadata);
            if (validationError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(f, context, isFeatureContent: false, out var outputFormat, out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            OgcFeaturesLog.CollectionRequested(logger, collectionId);

            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var requestedId = context.RequestServices.GetRequiredService<IRouteParameterValidator>().ValidateCollectionId(context);
            if (!requestedId.IsValid || string.IsNullOrWhiteSpace(requestedId.Value))
            {
                return StandardErrorHelpers.CreateBadRequest(context, requestedId.ErrorMessage ?? "Collection ID is required.");
            }

            collectionId = requestedId.Value;

            var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
                context,
                collectionId,
                requiredProtocol: OgcFeaturesProtocolName,
                preferExactPublicationId: true,
                preferAdvertisedCollectionId: true,
                cancellationToken: cancellationToken);
            if (!validation.IsValid)
            {
                return validation.ErrorResult!;
            }

            var resource = await CallerVisibleSchema.HideMaskedFieldsAsync(context, validation.Resource!, cancellationToken)
                .ConfigureAwait(false);
            var publication = validation.Publication!;
            var service = validation.Service;
            var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

            var editable = await CollectionEditability.IsEditableAsync(
                context, new OgcCollectionCacheEntry(publication, service, resource), cancellationToken).ConfigureAwait(false);

            var result = await CollectionsCacheHelper.FormatCollectionResponseAsync(
                context,
                outputFormat,
                new CollectionResponseFormatArgs
                {
                    CacheKey = CollectionsCacheHelper.BuildCollectionKey(
                        snapshot, context, new OgcCollectionCacheEntry(publication, service, resource) { Editable = editable }),
                    BuildAsync = () => BuildSingleCollectionPayloadAsync(new SingleCollectionBuildArgs
                    {
                        Request = request,
                        BaseUrl = baseUrl,
                        CollectionId = collectionId,
                        OutputFormat = outputFormat,
                        Resource = resource,
                        Publication = publication,
                        Service = service,
                        Editable = editable,
                        Snapshot = snapshot,
                        FeatureReader = featureReader,
                        CrsRegistry = crsRegistry,
                        CoordinateTransformService = coordinateTransformService,
                        CancellationToken = cancellationToken
                    })
                }).ConfigureAwait(false);
            OgcFeaturesLog.CollectionReturned(logger, collectionId, resource.Metadata.Name);
            return result;
        }
        catch (OperationCanceledException)
            when (TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            CollectionsEndpointLogging.LogCollectionQueryFailed(logger, collectionId, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the collection.");
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (Exception ex) when (ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (ResourceNotFoundException)
        {
            OgcFeaturesLog.CollectionNotFound(logger, collectionId);
            return StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.");
        }
        catch (InvalidOperationException ex)
        {
            CollectionsEndpointLogging.LogCollectionQueryFailed(logger, collectionId, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the collection.");
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure not already handled by the specific catches above must map
        // to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CollectionsEndpointLogging.LogCollectionQueryFailed(logger, collectionId, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateReadFailure(
                context,
                ex,
                "An error occurred while retrieving the collection.");
        }
    }

    private static async Task<IResult> HandleGetQueryables(
        string collectionId,
        HttpContext context,
        string? f,
        [FromServices] ILogger<OgcFeaturesEndpoints.OgcFeaturesEndpointsLog> logger)
    {
        try
        {
            var validationError = OgcCommonUtilities.ValidateQueryParameters(context.Request, OgcFeaturesUtilities.AllowedQueryParameters.Metadata);
            if (validationError is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
            }

            if (!OgcCommonUtilities.TryGetOutputFormat(
                    f,
                    context,
                    _queryablesFormatParameters,
                    _queryablesSupportedMediaTypes,
                    MediaTypes.SchemaJson,
                    out var outputFormat,
                    out var formatError))
            {
                return OgcCommonUtilities.CreateFormatError(context, formatError);
            }

            var effectiveToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var requestedId = context.RequestServices.GetRequiredService<IRouteParameterValidator>().ValidateCollectionId(context);
            if (!requestedId.IsValid || string.IsNullOrWhiteSpace(requestedId.Value))
            {
                return StandardErrorHelpers.CreateBadRequest(context, requestedId.ErrorMessage ?? "Collection ID is required.");
            }

            collectionId = requestedId.Value;
            OgcFeaturesLog.CollectionRequested(logger, collectionId);

            var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
                context,
                collectionId,
                requiredProtocol: OgcFeaturesProtocolName,
                preferExactPublicationId: true,
                preferAdvertisedCollectionId: true,
                cancellationToken: effectiveToken);
            if (!validation.IsValid)
            {
                return validation.ErrorResult!;
            }

            // A field the caller's mask withholds is not a queryable for that caller.
            var resource = await CallerVisibleSchema.HideMaskedFieldsAsync(context, validation.Resource!, effectiveToken)
                .ConfigureAwait(false);

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var queryablesId = $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(collectionId)}/queryables";

            // Build queryables schema from V2 resource fields
            var queryables = CreateQueryablesSchema(resource, queryablesId, validation.Publication?.FieldAliases);

            return OgcCommonUtilities.FormatMetadataResponse(queryables, OgcJsonContext.Default.QueryablesSchema, outputFormat, "Queryables");
        }
        catch (OperationCanceledException)
            when (TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            CollectionsEndpointLogging.LogCollectionQueryFailed(logger, collectionId, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the queryables schema.");
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (Exception ex) when (ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (ResourceNotFoundException)
        {
            OgcFeaturesLog.CollectionNotFound(logger, collectionId);
            return StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.");
        }
        catch (InvalidOperationException ex)
        {
            CollectionsEndpointLogging.LogCollectionQueryFailed(logger, collectionId, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the queryables schema.");
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure not already handled by the specific catches above must map
        // to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CollectionsEndpointLogging.LogCollectionQueryFailed(logger, collectionId, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the queryables schema.");
        }
    }

    private static async Task<Collections> BuildCollectionsPayloadAsync(CollectionsBuildArgs args)
    {
        var logger = args.Request.HttpContext.RequestServices.GetService<ILoggerFactory>()
            ?.CreateLogger("Honua.Protocols.OgcApi.Features.CollectionsEndpoints");
        var tracker = new OgcCollectionListingTracker(args.Request.HttpContext);
        var listed = await OgcCommonUtilities.ProjectWithLimitedConcurrencyAsync(
            args.VisiblePublications,
            (entry, ct) => TryCreateListedCollectionAsync(args, entry, (logger, tracker, ct)),
            args.CancellationToken).ConfigureAwait(false);
        var collections = tracker.Complete(listed.Select(static entry => entry.Collection));
        return CollectionsCacheHelper.FinalizeCollectionsResponse(args, collections);
    }

    private static async Task<ListedCollection> TryCreateListedCollectionAsync(
        CollectionsBuildArgs args,
        (MetadataV2Layer Publication, MetadataV2Service Service, MetadataV2Object Resource) entry,
        (ILogger? Logger, OgcCollectionListingTracker Tracker, CancellationToken CancellationToken) state)
    {
        try
        {
            var reader = await ResolveCollectionReaderAsync(
                    args.Request,
                    CollectionLayer(args.Snapshot, (entry.Service, entry.Publication, entry.Resource)),
                    args.FeatureReader)
                .ConfigureAwait(false);
            var built = await CreateCollectionAsync(
                entry.Resource, entry.Publication, entry.Service,
                args.Snapshot, args.BaseUrl, (reader, state.Logger),
                args.CrsRegistry, args.CoordinateTransformService, state.CancellationToken).ConfigureAwait(false);
            var editable = args.EditableByPublicationId is not null
                && args.EditableByPublicationId.TryGetValue(entry.Publication.Metadata.Id, out var isEditable)
                ? isEditable
                : (bool?)null;
            return new ListedCollection(built with { Editable = editable });
        }
        catch (Exception ex) when (state.Tracker.TryRecordUnavailable(ex, state.CancellationToken))
        {
            if (state.Logger is not null)
            {
                var collectionId = LayerValidationHelpers.AdvertisedCollectionId(args.Snapshot, entry.Publication, entry.Resource)
                    ?? entry.Publication.ServiceLocalId ?? entry.Resource.Metadata.Name;
                CollectionsEndpointLogging.LogCollectionSourceUnavailable(state.Logger, collectionId, ex);
            }
            return new ListedCollection(null);
        }
    }

    private sealed record ListedCollection(CollectionInfo? Collection);

    private static async Task<CollectionInfo> BuildSingleCollectionPayloadAsync(SingleCollectionBuildArgs args)
    {
        var logger = args.Request.HttpContext.RequestServices.GetService<ILoggerFactory>()
            ?.CreateLogger("Honua.Protocols.OgcApi.Features.CollectionsEndpoints");
        var featureReader = args.Service is null
            ? args.FeatureReader
            : await ResolveCollectionReaderAsync(
                args.Request, CollectionLayer(args.Snapshot, (args.Service, args.Publication, args.Resource)), args.FeatureReader)
                .ConfigureAwait(false);
        var built = await CreateCollectionAsync(
            args.Resource, args.Publication, args.Service,
            args.Snapshot, args.BaseUrl, (featureReader, logger),
            args.CrsRegistry, args.CoordinateTransformService, args.CancellationToken).ConfigureAwait(false);
        return CollectionsCacheHelper.FinalizeSingleCollectionResponse(args, built with { Editable = args.Editable });
    }

    // A collection's temporal extent is read like its items: a layer published from a customer's table through
    // the reader bound to its storage, anything else through the server's store.
    private static async Task<IFeatureReader> ResolveCollectionReaderAsync(
        HttpRequest request,
        MetadataV2ServiceLayerTriple layer,
        IFeatureReader serverStore)
    {
        var sourceReader = await LayerFeatureReaders.ResolveSourceAsync(
            request.HttpContext.RequestServices, layer, request.HttpContext.RequestAborted).ConfigureAwait(false);
        return sourceReader ?? serverStore;
    }

    private static MetadataV2ServiceLayerTriple CollectionLayer(
        MetadataV2GraphSnapshot snapshot,
        (MetadataV2Service Service, MetadataV2Layer Publication, MetadataV2Object Resource) layer)
        => new(layer.Service, layer.Publication, layer.Resource)
        {
            StorageLayerId = snapshot.ResolveStorageLayerId(layer.Publication),
            Snapshot = snapshot
        };

    // Metadata v2 builder for an OGC API Features CollectionInfo. The collection
    // id is the publication's ServiceLocalId, falling back to its resource name when the
    // publication carries no explicit local id. Spatial extent is read from the typed
    // MetadataV2ObjectSpatial slot on the resource; temporal extent is computed
    // from the V2 temporal helpers keyed on the resolved storage layer id.
    private static async Task<CollectionInfo> CreateCollectionAsync(
        MetadataV2Object resource,
        MetadataV2Layer publication,
        MetadataV2Service? service,
        MetadataV2GraphSnapshot snapshot,
        string baseUrl,
        (IFeatureReader Reader, ILogger? Logger) reader,
        ICrsRegistry crsRegistry,
        ICoordinateTransformService coordinateTransformService,
        CancellationToken cancellationToken)
    {
        var collectionId = LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, resource)
            ?? resource.Metadata.Name;
        var descriptive = DescriptiveMetadataResolver.ForDataset(snapshot.Graph, new(resource, service, publication));
        var displayName = descriptive.Title;
        var description = descriptive.Description;
        var itemsBaseHref = $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(collectionId)}/items";
        var collectionSegment = Uri.EscapeDataString(collectionId);
        var collectionLinks = ImmutableArray.CreateBuilder<Link>();
        var governance = DescriptiveMetadataResolver.GovernanceFor(snapshot.Graph, resource, service);

        // Self link
        collectionLinks.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{collectionSegment}",
            rel: RelationTypes.Self,
            type: MediaTypes.Json,
            title: displayName));

        foreach (var governanceLink in governance.Links.Where(link =>
                     string.Equals(link.Rel, RelationTypes.License, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(link.Rel, RelationTypes.DescribedBy, StringComparison.OrdinalIgnoreCase)))
        {
            collectionLinks.Add(new Link
            {
                Href = governanceLink.Href,
                Rel = governanceLink.Rel,
                Type = governanceLink.Type,
                Title = governanceLink.Title,
                HrefLang = governanceLink.Hreflang
            });
        }

        if (!governance.Links.Any(link =>
                string.Equals(link.Rel, RelationTypes.License, StringComparison.OrdinalIgnoreCase)) &&
            SpdxLicensePolicy.GetLicenseUrl(governance.License) is { } derivedLicenseUrl)
        {
            collectionLinks.Add(new Link
            {
                Href = derivedLicenseUrl,
                Rel = RelationTypes.License,
                Title = governance.License
            });
        }

        // Items links for all supported encodings
        foreach (var format in OgcFeaturesUtilities.FeatureFormats)
        {
            var href = string.Equals(format.QueryValue, "geojson", StringComparison.OrdinalIgnoreCase)
                ? itemsBaseHref
                : $"{itemsBaseHref}?f={Uri.EscapeDataString(format.QueryValue)}";
            collectionLinks.Add(Link.Create(
                href: href,
                rel: RelationTypes.Items,
                type: format.MediaType,
                title: $"Items ({format.Title})"));
        }

        // Data link (alternate to items)
        collectionLinks.Add(Link.Create(
            href: itemsBaseHref,
            rel: RelationTypes.Data,
            type: MediaTypes.GeoJson,
            title: "Data"));

        if (ServiceProtocols.IsProtocolEnabled(service, publication, OgcApiMapsProtocolName))
        {
            collectionLinks.Add(Link.Create(
                href: $"{baseUrl}/ogc/maps/collections/{collectionSegment}/map",
                rel: RelationTypes.Map,
                type: "image/png",
                title: "Map"));
        }

        // Parent (collections)
        collectionLinks.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections",
            rel: "parent",
            type: MediaTypes.Json,
            title: "Collections"));

        // Queryables link
        collectionLinks.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{collectionSegment}/queryables",
            rel: RelationTypes.Queryables,
            type: MediaTypes.SchemaJson,
            title: "Queryables"));

        // GDAL 3.8's draft Part 3 implementation recognizes the short relation.
        collectionLinks.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections/{collectionSegment}/queryables",
            rel: "queryables",
            type: MediaTypes.Json,
            title: "Queryables (legacy clients)"));

        var storageLayerId = snapshot.ResolveStorageLayerId(publication);
        if (storageLayerId.HasValue)
        {
            collectionLinks.Add(Link.Create(
                href: $"{baseUrl}/api/styles/{Uri.EscapeDataString(publication.Metadata.Id)}.json",
                rel: RelationTypes.Style,
                type: MediaTypes.Json,
                title: "Style"));

        }

        // OGC API - Styles (ADR-0048): the styleId is the collection's catalog id, unique across
        // services (forward-compatible with the Phase 2 styleId catalog). The Styles API publishes a
        // stylesheet for every storage-bound feature collection — its stored style or the
        // layer default — so advertise the link exactly then; a link it would not serve must
        // not be advertised.
        if (storageLayerId.HasValue && resource.Type == MetadataV2ObjectType.FeatureDataset)
        {
            var styleId = Uri.EscapeDataString(LayerStyleIds.Of(resource));

            // Styles list scoped to this collection.
            collectionLinks.Add(Link.Create(
                href: $"{baseUrl}/ogc/styles",
                rel: RelationTypes.Styles,
                type: MediaTypes.Json,
                title: "Styles"));

            // The collection's OGC stylesheet (content-negotiated encoding).
            collectionLinks.Add(Link.Create(
                href: $"{baseUrl}/ogc/styles/{styleId}",
                rel: RelationTypes.Stylesheet,
                type: MediaTypes.GlStyle,
                title: "Stylesheet"));
        }

        if (ServiceProtocols.IsProtocolEnabled(service, publication, OgcApiTilesProtocolName))
        {
            collectionLinks.Add(Link.Create(
                href: $"{baseUrl}/ogc/tiles/collections/{collectionSegment}/tiles",
                rel: RelationTypes.TilesetsVector,
                type: MediaTypes.Json,
                title: "Vector tilesets"));
        }

        SpatialExtent? spatialExtent = null;
        var bbox = resource.ReadBbox();
        if (bbox is not null)
        {
            var extentSrid = resource.ReadSrid() ?? 4326;
            (double Lon, double Lat) min;
            (double Lon, double Lat) max;
            var transformedToCrs84 = false;
            (double Lon, double Lat) minTransformed = default;
            (double Lon, double Lat) maxTransformed = default;
            if (extentSrid != 4326)
            {
                // One extent transform, including the outward margin. Transforming the two
                // opposite corners with a different formula than feature output leaves edge
                // points just outside the advertised box.
                var extentResult = await OgcExtentTransformer.TryTransformExtentToCrs84Async(
                    bbox.West,
                    bbox.South,
                    bbox.East,
                    bbox.North,
                    extentSrid,
                    coordinateTransformService,
                    cancellationToken).ConfigureAwait(false);
                if (extentResult.HasValue)
                {
                    minTransformed = (extentResult.Value.MinLon, extentResult.Value.MinLat);
                    maxTransformed = (extentResult.Value.MaxLon, extentResult.Value.MaxLat);
                    transformedToCrs84 = true;
                }
            }

            if (extentSrid == 4326 || transformedToCrs84)
            {
                if (extentSrid == 4326)
                {
                    min = (bbox.West, bbox.South);
                    max = (bbox.East, bbox.North);
                }
                else
                {
                    min = minTransformed;
                    max = maxTransformed;
                }

                spatialExtent = new SpatialExtent
                {
                    BoundingBox = ImmutableArray.Create(ImmutableArray.Create(min.Lon, min.Lat, max.Lon, max.Lat)),
                    Crs = OgcFeaturesUtilities.Crs84Uri
                };
            }
        }

        TemporalExtent? temporalExtent = null;
        if (storageLayerId.HasValue)
        {
            using var layerScope = LayerDefinitionFilterScope.Push(publication);
            temporalExtent = await OgcQueryablesUtilities.BuildTemporalExtentAsync(
                new OgcQueryablesUtilities.TemporalExtentRead
                {
                    Resource = resource,
                    LayerIndex = storageLayerId.Value,
                    FeatureReader = reader.Reader,
                    Logger = reader.Logger
                },
                cancellationToken).ConfigureAwait(false);
        }

        var extent = spatialExtent == null && temporalExtent == null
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
                // PostGIS WGS84 ordinates are longitude/latitude. Advertise that
                // order so clients use the same CRS for pages and default items.
                resourceSrid.Value == 4326 ? OgcFeaturesUtilities.Crs84Uri : resourceSrid.Value.ToOgcCrs(),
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
            Description = description,
            Attribution = descriptive.Attribution,
            Keywords = DescriptiveMembers.Keywords(descriptive.Keywords),
            Themes = DescriptiveMembers.Themes(descriptive.Themes),
            Language = DescriptiveMembers.Language(descriptive.Language),
            Links = collectionLinks.ToImmutable(),
            Extent = extent,
            Crs = supportedCrs,
            StorageCrs = storageCrsDefinition?.Uri,
            GeometryType = resource.Spatial?.GeometryType.ToString()
        };
    }

    // Builds the OGC API Features queryables JSON Schema from
    // MetadataV2Object.SchemaFields, with the primary geometry field
    // resolved via MetadataV2SpatialExtensions.FindPrimaryGeometryField.
    private static QueryablesSchema CreateQueryablesSchema(
        MetadataV2Object resource,
        string queryablesId,
        IReadOnlyDictionary<string, string>? fieldAliases = null)
    {
        var exposed = OgcExposedFieldMapping.For(resource, fieldAliases);
        var properties = ImmutableDictionary.CreateBuilder<string, JsonSchemaProperty>();
        var requiredFields = new List<string>();
        var geometryField = resource.FindPrimaryGeometryField();
        var geometryFieldName = geometryField?.Name;

        foreach (var field in resource.SchemaFields)
        {
            // Skip the primary geometry field — it gets a dedicated geometry property below.
            if (geometryFieldName is not null &&
                string.Equals(field.Name, geometryFieldName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!OgcFeaturesUtilities.IsSimpleQueryableField(field) || OgcExposedFieldMapping.IsComputed(field))
            {
                continue;
            }

            var exposedName = exposed.ExposedNameOf(field);
            properties[exposedName] = ConvertFieldToJsonSchemaProperty(field);

            if (!field.Nullable)
            {
                requiredFields.Add(exposedName);
            }
        }

        if (geometryField is not null)
        {
            var exposedGeometryName = exposed.ExposedNameOf(geometryField);
            properties[exposedGeometryName] = new JsonSchemaProperty
            {
                Type = "object",
                Title = "Geometry",
                Description = "Geometric representation of the feature",
                Format = "geometry",
                Ref = "https://geojson.org/schema/Geometry.json"
            };
        }

        var displayName = resource.Metadata.Title ?? resource.Metadata.Name;

        return new QueryablesSchema
        {
            Id = queryablesId,
            Type = "object",
            Title = $"Queryables for {displayName}",
            Description = $"Schema for queryable properties of the {displayName} collection",
            Properties = properties.ToImmutable(),
            Required = requiredFields.ToImmutableArray(),
            LegacyQueryables = properties
                .Where(static property => property.Value.Type != "object")
                .OrderBy(static property => property.Key, StringComparer.Ordinal)
                .Select(static property => new LegacyQueryable { Id = property.Key, Type = property.Value.Type })
                .ToImmutableArray()
        };
    }

    private static JsonSchemaProperty ConvertFieldToJsonSchemaProperty(MetadataV2Field field)
    {
        var (type, format) = GetJsonSchemaTypeAndFormatV2(field.Type);

        return new JsonSchemaProperty
        {
            Type = type,
            Format = format,
            Title = field.Title ?? field.Name,
            Description = field.Description
        };
    }

    private static (string type, string? format) GetJsonSchemaTypeAndFormatV2(MetadataV2FieldType type)
        => type switch
        {
            MetadataV2FieldType.String => ("string", null),
            MetadataV2FieldType.Integer => ("integer", null),
            MetadataV2FieldType.BigInteger => ("integer", null),
            MetadataV2FieldType.Double => ("number", "double"),
            MetadataV2FieldType.Decimal => ("number", null),
            MetadataV2FieldType.Float => ("number", "float"),
            MetadataV2FieldType.Boolean => ("boolean", null),
            MetadataV2FieldType.DateTime => ("string", "date-time"),
            MetadataV2FieldType.TimestampOffset => ("string", "date-time"),
            MetadataV2FieldType.Date => ("string", "date"),
            MetadataV2FieldType.Time => ("string", "time"),
            MetadataV2FieldType.Uuid => ("string", "uuid"),
            _ => ("string", null)
        };
}

internal static partial class CollectionsEndpointLogging
{
    [LoggerMessage(EventId = 5201, Level = LogLevel.Warning,
        Message = "Invalid collections request received")]
    public static partial void LogInvalidCollectionsRequest(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5203, Level = LogLevel.Error,
        Message = "Collections query failed")]
    public static partial void LogCollectionsQueryFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5205, Level = LogLevel.Error,
        Message = "Collection query failed for ID: {CollectionId}")]
    public static partial void LogCollectionQueryFailed(ILogger logger, string collectionId, Exception exception);

    [LoggerMessage(EventId = 5206, Level = LogLevel.Warning,
        Message = "Skipping OGC Features collection {CollectionId} because its data source is unavailable.")]
    public static partial void LogCollectionSourceUnavailable(ILogger logger, string collectionId, Exception exception);
}
