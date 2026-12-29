// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Stac.Models;
using Honua.Protocols.Stac.Services;
using Microsoft.AspNetCore.Mvc;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.Stac;

internal static class CollectionEndpoints
{
    // stac-api-validator (Filter Extension) only accepts JSON Schema draft 2019-09 or
    // draft-07 for the queryables document's "$schema". The shared QueryablesSchema model
    // defaults to draft 2020-12 (used by OGC API Features Part 3), so the STAC queryables
    // documents pin draft 2019-09 explicitly to satisfy the validator.
    private const string QueryablesJsonSchemaDraft = "https://json-schema.org/draft/2019-09/schema";

    public static IEndpointRouteBuilder MapStacCollectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        MapCollectionMetadataRoutes(endpoints);
        MapQueryablesRoutes(endpoints);
        return endpoints;
    }

    private static void MapCollectionMetadataRoutes(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/stac/collections", HandleGetCollections)
            .WithDisplayName("STAC Collections")
            .WithName("StacCollections")
            .WithSummary("Get all STAC collections")
            .WithDescription("Lists all available STAC collections")
            .WithTags("STAC")
            .CacheOutput("StacCollections")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .WithETag()
            .Produces<StacCollectionsResponse>(200, MediaTypes.Json)
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/stac/collections/{collectionId}", HandleGetCollection)
            .WithDisplayName("STAC Collection")
            .WithName("StacCollection")
            .WithSummary("Get a STAC collection by ID")
            .WithDescription("Returns a single STAC collection with extent and links")
            .WithTags("STAC")
            .CacheOutput("StacCollection")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .WithETag()
            .Produces<StacCollection>(200, MediaTypes.Json)
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(409);
    }

    // The Filter Extension (https://api.stacspec.org/v1.0.0/item-search#filter) requires both
    // of these queryables endpoints to be present.  They describe the filterable properties
    // of the catalog / a specific collection as a JSON Schema document.
    private static void MapQueryablesRoutes(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/stac/queryables", HandleGetCatalogQueryables)
            .WithDisplayName("STAC Catalog Queryables")
            .WithName("StacCatalogQueryables")
            .WithSummary("Get queryable properties for all STAC collections")
            .WithDescription("Returns a JSON Schema document describing the properties that can be used in CQL2 filter expressions across all collections")
            .WithTags("STAC")
            .Produces<QueryablesSchema>(200, MediaTypes.SchemaJson)
            .Produces<QueryablesSchema>(200, MediaTypes.Json)
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/stac/collections/{collectionId}/queryables", HandleGetCollectionQueryables)
            .WithDisplayName("STAC Collection Queryables")
            .WithName("StacCollectionQueryables")
            .WithSummary("Get queryable properties for a specific STAC collection")
            .WithDescription("Returns a JSON Schema document describing the properties that can be used in CQL2 filter expressions for the specified collection")
            .WithTags("STAC")
            .Produces<QueryablesSchema>(200, MediaTypes.SchemaJson)
            .Produces<QueryablesSchema>(200, MediaTypes.Json)
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(409);
    }

    private static async Task<IResult> HandleGetCollections(
        HttpContext context,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ICoordinateTransformService? coordinateTransformService,
        [FromServices] ILogger<StacEndpoints.StacEndpointsLog> logger)
    {
        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.Collections,
            "/stac/collections",
            HttpMethods.Get);
        StacLog.CollectionsRequested(logger);

        if (StacQueryValidation.Validate(
            context, OgcCommonUtilities.ValidateQueryParameters(context.Request, StacConstants.AllowedQueryParameters.Collections)) is { } validationError)
        {
            StacTelemetry.SetFailed(activity, "invalid_query_parameters");
            return validationError;
        }

        try
        {
            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var stacBase = $"{baseUrl}/stac";

            var visible = (await WithCallerSchemasAsync(context,
                    await StacV2Lookups.ResolveVisibleStacPublicationsAsync(context, cancellationToken).ConfigureAwait(false),
                    cancellationToken).ConfigureAwait(false))
                .Where(static item => item.Publication.IsAdvertised())
                .ToArray();

            var result = await MetadataDocumentByteCache.GetOrBuildJsonAsync(
                context,
                new JsonMetadataCacheRequest<StacCollectionsResponse>
                {
                    CacheKey = StacCollectionsCacheHelper.BuildCollectionsKey(baseUrl, visible),
                    TypeInfo = StacJsonContext.Default.StacCollectionsResponse,
                    BuildAsync = () => BuildStacCollectionsPayloadAsync(
                        new StacCollectionsBuildArgs
                        {
                            Context = context,
                            Logger = logger,
                            Visible = visible,
                            BaseUrl = baseUrl,
                            StacBase = stacBase,
                            FeatureReader = featureReader,
                            CoordinateTransformService = coordinateTransformService,
                            CancellationToken = cancellationToken
                        })
                }).ConfigureAwait(false);

            StacLog.CollectionsReturned(logger, visible.Length);
            StacTelemetry.SetResultCount(activity, visible.Length);
            return result;
        }
        catch (OperationCanceledException ex)
            when (TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            StacTelemetry.RecordException(activity, ex);
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            StacTelemetry.RecordException(activity, ex);
            StacLog.OperationFailed(logger, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Endpoint boundary: catch-all is intentional here, telemetry-recorded and logged below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StacTelemetry.RecordException(activity, ex);
            StacLog.OperationFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(
                context, ex, "An error occurred while retrieving STAC collections.");
        }
    }

    private static async Task<IResult> HandleGetCollection(
        string collectionId,
        HttpContext context,
        [FromServices] IFeatureReader featureReader,
        [FromServices] ICoordinateTransformService? coordinateTransformService,
        [FromServices] ILogger<StacEndpoints.StacEndpointsLog> logger)
    {
        using var activity = StacTelemetry.StartActivity(
            StacTelemetry.Operations.Collection,
            "/stac/collections/{collectionId}",
            HttpMethods.Get,
            collectionId);
        StacLog.CollectionRequested(logger, collectionId);

        if (StacQueryValidation.Validate(
            context, OgcCommonUtilities.ValidateQueryParameters(context.Request, StacConstants.AllowedQueryParameters.Collections)) is { } validationError)
        {
            StacTelemetry.SetFailed(activity, "invalid_query_parameters");
            return validationError;
        }

        try
        {
            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

            var resolution = await StacV2Lookups.ResolveStacPublicationResultAsync(
                context, collectionId, cancellationToken).ConfigureAwait(false);
            if (resolution.AmbiguityError is not null)
            {
                StacTelemetry.SetFailed(activity, "collection_ambiguous");
                return StandardErrorHelpers.CreateConflict(context, resolution.AmbiguityError);
            }

            var resolved = resolution.Publication;
            if (resolved is null)
            {
                StacTelemetry.SetFailed(activity, "collection_not_found");
                StacLog.CollectionNotFound(logger, collectionId);
                return StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.");
            }

            var accessError = await Honua.Infrastructure.Authentication.AccessPolicyHelpers
                .RequireResourceAccessAsync(context, resolved.Value.Resource, resolved.Value.Service, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (accessError != null)
            {
                StacTelemetry.SetFailed(activity, "collection_forbidden");
                return accessError;
            }

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var resolvedEntry = await WithCallerSchemaAsync(context, resolved.Value, cancellationToken).ConfigureAwait(false);
            var cacheKey = StacCollectionsCacheHelper.BuildCollectionKey(baseUrl, resolvedEntry);
            var result = await MetadataDocumentByteCache.GetOrBuildJsonAsync(
                context,
                new JsonMetadataCacheRequest<StacCollection>
                {
                    CacheKey = cacheKey,
                    TypeInfo = StacJsonContext.Default.StacCollection,
                    BuildAsync = () => StacMappingService.MapResourceToCollectionAsync(
                        resolvedEntry,
                        new(featureReader, baseUrl, coordinateTransformService) { Http = context },
                        cancellationToken)
                }).ConfigureAwait(false);

            StacTelemetry.SetResultCount(activity, 1);
            return result;
        }
        catch (OperationCanceledException ex)
            when (TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            StacTelemetry.RecordException(activity, ex);
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Endpoint boundary: catch-all is intentional here, telemetry-recorded and logged below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StacTelemetry.RecordException(activity, ex);
            StacLog.OperationFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(
                context, ex, "An error occurred while retrieving the STAC collection.");
        }
    }

    private static Task<IResult> HandleGetCatalogQueryables(
        HttpContext context,
        [FromServices] ILogger<StacEndpoints.StacEndpointsLog> logger)
    {
        if (StacQueryValidation.Validate(
            context, OgcCommonUtilities.ValidateQueryParameters(context.Request, StacConstants.AllowedQueryParameters.Catalog)) is { } validationError)
        {
            return Task.FromResult(validationError);
        }

        try
        {
            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var queryablesId = $"{baseUrl}/stac/queryables";

            // Return a minimal catalog-level queryables document describing properties
            // that are common across all STAC collections (STAC common metadata fields).
            var schema = BuildCatalogQueryablesSchema(queryablesId);

            return Task.FromResult(Results.Json(schema, StacJsonContext.Default.QueryablesSchema, MediaTypes.SchemaJson));
        }
        // Endpoint boundary: catch-all is intentional here, already logged below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StacLog.OperationFailed(logger, ex);
            return Task.FromResult(StandardErrorHelpers.CreateInternalServerError(
                context, "An error occurred while retrieving the STAC catalog queryables."));
        }
    }

    private static async Task<IResult> HandleGetCollectionQueryables(
        string collectionId,
        HttpContext context,
        [FromServices] ILogger<StacEndpoints.StacEndpointsLog> logger)
    {
        if (StacQueryValidation.Validate(
            context, OgcCommonUtilities.ValidateQueryParameters(context.Request, StacConstants.AllowedQueryParameters.Collections)) is { } validationError)
        {
            return validationError;
        }

        try
        {
            var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

            var resolution = await StacV2Lookups.ResolveStacPublicationResultAsync(
                context, collectionId, cancellationToken).ConfigureAwait(false);
            if (resolution.AmbiguityError is not null)
            {
                return StandardErrorHelpers.CreateConflict(context, resolution.AmbiguityError);
            }

            var resolved = resolution.Publication;
            if (resolved is null)
            {
                StacLog.CollectionNotFound(logger, collectionId);
                return StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.");
            }

            // BH-S-01: mirror HandleGetCollection's access check so the field schema of a
            // private collection is not visible to unauthenticated / unauthorised callers.
            var accessError = await Honua.Infrastructure.Authentication.AccessPolicyHelpers
                .RequireResourceAccessAsync(context, resolved.Value.Resource, resolved.Value.Service, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var escapedCollectionId = Uri.EscapeDataString(collectionId);
            var queryablesId = $"{baseUrl}/stac/collections/{escapedCollectionId}/queryables";

            var callerEntry = await WithCallerSchemaAsync(context, resolved.Value, cancellationToken).ConfigureAwait(false);
            var schema = BuildCollectionQueryablesSchema(callerEntry.Resource, queryablesId);

            return Results.Json(schema, StacJsonContext.Default.QueryablesSchema, MediaTypes.SchemaJson);
        }
        catch (OperationCanceledException)
            when (TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context).IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Endpoint boundary: catch-all is intentional here, already logged below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StacLog.OperationFailed(logger, ex);
            return StandardErrorHelpers.CreateReadFailure(
                context, ex, "An error occurred while retrieving the STAC collection queryables.");
        }
    }

    // Collections are built from the caller's view of each resource, so a masked field's values never reach them.
    private static async Task<StacV2Lookups.ResolvedStacPublication> WithCallerSchemaAsync(
        HttpContext context, StacV2Lookups.ResolvedStacPublication entry, CancellationToken cancellationToken)
        => entry with
        {
            Resource = await Honua.Infrastructure.Authentication.CallerVisibleSchema
                .HideMaskedFieldsAsync(context, entry.Resource, cancellationToken).ConfigureAwait(false),
        };

    private static async Task<StacV2Lookups.ResolvedStacPublication[]> WithCallerSchemasAsync(
        HttpContext context, StacV2Lookups.ResolvedStacPublication[] entries, CancellationToken cancellationToken)
    {
        var callerEntries = new List<StacV2Lookups.ResolvedStacPublication>(entries.Length);
        foreach (var entry in entries)
        {
            if (await Honua.Infrastructure.Authentication.CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, entry.Resource, cancellationToken).ConfigureAwait(false) is { } callerResource)
            {
                callerEntries.Add(entry with { Resource = callerResource });
            }
        }

        return [.. callerEntries];
    }

    private sealed class StacCollectionsBuildArgs
    {
        internal required HttpContext Context { get; init; }
        internal required ILogger Logger { get; init; }
        internal required StacV2Lookups.ResolvedStacPublication[] Visible { get; init; }
        internal required string BaseUrl { get; init; }
        internal required string StacBase { get; init; }
        internal required IFeatureReader FeatureReader { get; init; }
        internal required ICoordinateTransformService? CoordinateTransformService { get; init; }
        internal required CancellationToken CancellationToken { get; init; }
    }

    private static async Task<StacCollectionsResponse> BuildStacCollectionsPayloadAsync(StacCollectionsBuildArgs args)
    {
        var listing = new StacCollectionListing(args.Context, args.Logger);
        var mapping = new StacMappingService.CollectionMappingContext(
            args.FeatureReader, args.BaseUrl, args.CoordinateTransformService)
        {
            Http = args.Context
        };
        var collections = listing.Complete(await OgcCommonUtilities.ProjectWithLimitedConcurrencyAsync(
            args.Visible,
            (resolved, ct) => listing.MapAsync(resolved, mapping, ct),
            args.CancellationToken).ConfigureAwait(false));

        var links = ImmutableArray.Create(
            Link.Create(
                href: $"{args.StacBase}/collections",
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: "Collections"),
            Link.Create(
                href: args.StacBase,
                rel: StacConstants.StacRelations.Root,
                type: MediaTypes.Json,
                title: "STAC Catalog"));

        return new StacCollectionsResponse
        {
            Collections = collections,
            Links = links
        };
    }

    private static QueryablesSchema BuildCatalogQueryablesSchema(string schemaId)
    {
        var properties = ImmutableDictionary.CreateBuilder<string, JsonSchemaProperty>();

        properties["datetime"] = new JsonSchemaProperty
        {
            Type = "string",
            Format = "date-time",
            Title = "Date and Time",
            Description = "The searchable date and time of the resource in UTC (RFC 3339)"
        };
        properties["geometry"] = new JsonSchemaProperty
        {
            Type = "object",
            Title = "Geometry",
            Description = "Geometric representation of the item",
            Format = "geometry",
            Ref = "https://geojson.org/schema/Geometry.json"
        };
        properties["id"] = new JsonSchemaProperty
        {
            Type = "string",
            Title = "Item ID",
            Description = "Unique provider-assigned identifier for the item"
        };
        properties["collection"] = new JsonSchemaProperty
        {
            Type = "string",
            Title = "Collection",
            Description = "The identifier of the STAC collection this item belongs to"
        };

        return new QueryablesSchema
        {
            Id = schemaId,
            Schema = QueryablesJsonSchemaDraft,
            Type = "object",
            Title = "STAC Catalog Queryables",
            Description = "Common queryable properties available across all STAC collections",
            Properties = properties.ToImmutable()
        };
    }

    private static QueryablesSchema BuildCollectionQueryablesSchema(
        MetadataV2Object resource,
        string schemaId)
    {
        var properties = ImmutableDictionary.CreateBuilder<string, JsonSchemaProperty>();
        var requiredFields = new List<string>();
        var geometryField = resource.FindPrimaryGeometryField();
        var geometryFieldName = geometryField?.Name;

        // STAC core queryables (id, collection, datetime) are filterable on every collection per
        // the STAC API Filter Extension, independent of the resource schema. They are not physical
        // storage columns, so the search filter pipeline rewrites them to storage fields
        // (Cql2FilterProcessor.RewriteStacCoreQueryables); advertise them here so the document does
        // not declare them away under additionalProperties:false.
        properties["id"] = new JsonSchemaProperty
        {
            Type = "string",
            Title = "Item ID",
            Description = "Unique provider-assigned identifier for the item"
        };
        properties["collection"] = new JsonSchemaProperty
        {
            Type = "string",
            Title = "Collection",
            Description = "The identifier of the STAC collection this item belongs to"
        };
        properties["datetime"] = new JsonSchemaProperty
        {
            Type = "string",
            Format = "date-time",
            Title = "Date and Time",
            Description = "The searchable date and time of the item in UTC (RFC 3339)"
        };

        foreach (var field in resource.VisibleSchemaFields())
        {
            if (geometryFieldName is not null &&
                string.Equals(field.Name, geometryFieldName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!OgcQueryablesUtilities.IsSimpleQueryableField(field))
            {
                continue;
            }

            properties[field.Name] = ConvertFieldToJsonSchemaProperty(field);

            if (!field.Nullable)
            {
                requiredFields.Add(field.Name);
            }
        }

        if (geometryField is not null)
        {
            properties[geometryField.Name] = new JsonSchemaProperty
            {
                Type = "object",
                Title = "Geometry",
                Description = "Geometric representation of the feature",
                Format = "geometry",
                Ref = "https://geojson.org/schema/Geometry.json"
            };
        }

        var displayName = resource.Metadata.Title ?? resource.Metadata.Name ?? schemaId;

        return new QueryablesSchema
        {
            Id = schemaId,
            Schema = QueryablesJsonSchemaDraft,
            Type = "object",
            Title = $"Queryables for {displayName}",
            Description = $"Schema for queryable properties of the {displayName} collection",
            Properties = properties.ToImmutable(),
            Required = requiredFields.Count > 0
                ? requiredFields.ToImmutableArray()
                : (ImmutableArray<string>?)null
        };
    }

    private static JsonSchemaProperty ConvertFieldToJsonSchemaProperty(MetadataV2Field field)
    {
        var (type, format) = field.Type switch
        {
            MetadataV2FieldType.String => ("string", (string?)null),
            MetadataV2FieldType.Integer => ("integer", (string?)null),
            MetadataV2FieldType.BigInteger => ("integer", (string?)null),
            MetadataV2FieldType.Double => ("number", "double"),
            MetadataV2FieldType.Decimal => ("number", (string?)null),
            MetadataV2FieldType.Float => ("number", "float"),
            MetadataV2FieldType.Boolean => ("boolean", (string?)null),
            MetadataV2FieldType.DateTime => ("string", "date-time"),
            MetadataV2FieldType.TimestampOffset => ("string", "date-time"),
            MetadataV2FieldType.Date => ("string", "date"),
            MetadataV2FieldType.Time => ("string", "time"),
            MetadataV2FieldType.Uuid => ("string", "uuid"),
            _ => ("string", (string?)null)
        };

        return new JsonSchemaProperty
        {
            Type = type,
            Format = format,
            Title = field.Title ?? field.Name,
            Description = field.Description
        };
    }
}
