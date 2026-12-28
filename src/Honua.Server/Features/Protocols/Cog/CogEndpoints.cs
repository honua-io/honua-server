// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Protocols.Cog.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed class CogEndpointsLog;

internal static class CogEndpoints
{
    private const string DuplicateRegistrationMessage =
        "A cloud raster with the same layer, provider, bucket, and object key is already registered.";

    private const string StorageLayerIdRequiredMessage =
        "layerId must be a storage layer id; a service layer index is not accepted.";

    public static void MapCogEndpoints(
        this IEndpointRouteBuilder endpoints,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.All;

        if (plane.IncludesAdmin)
        {
            MapCogAdminEndpoints(endpoints);
        }

        if (plane.IncludesPublic)
        {
            MapCogTileEndpoints(endpoints);
        }
    }

    private static void MapCogAdminEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/cloud-rasters")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Cloud Rasters")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        var register = AdminHttpOperationRouteBinding.ForOperate("admin.cloud-rasters.register", "/cloud-rasters");
        group.MapMethods(register.RoutePattern, register.Methods, HandleRegister)
            .WithAdminOperation(register.Definition)
            .WithDisplayName("Register COG")
            .WithSummary("Register a cloud-hosted COG for direct serving");

        group.MapGet("/", HandleList)
            .WithDisplayName("List COGs")
            .WithSummary("List registered COGs for a layer");

        group.MapGet("/{id:long}", HandleGet)
            .WithDisplayName("Get COG")
            .WithSummary("Get registration details for a COG");

        var unregister = AdminHttpOperationRouteBinding.ForOperate("admin.cloud-rasters.unregister", "/cloud-rasters", "/{id:long}");
        group.MapMethods(unregister.RoutePattern, unregister.Methods, HandleDelete)
            .WithAdminOperation(unregister.Definition)
            .WithDisplayName("Unregister COG")
            .WithSummary("Unregister a COG");

        var refresh = AdminHttpOperationRouteBinding.ForOperate("admin.cloud-rasters.refresh", "/cloud-rasters", "/{id:long}/refresh");
        group.MapMethods(refresh.RoutePattern, refresh.Methods, HandleRefresh)
            .WithAdminOperation(refresh.Definition)
            .WithDisplayName("Refresh COG Metadata")
            .WithSummary("Re-scan COG metadata from cloud storage");
    }

    private static void MapCogTileEndpoints(IEndpointRouteBuilder endpoints)
    {
        var publicTiles = endpoints.MapGroup("/api/v{version:apiVersion}/cloud-rasters")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Cloud Rasters", "Tiles");

        publicTiles.MapGet("/{id:long}/tiles/{tms}/{z:int}/{x:int}/{y:int}.{format}", HandleGetTile)
            .WithDisplayName("Get COG Tile")
            .WithSummary("Serve a direct tile from a registered cloud-optimized GeoTIFF");
    }

    private static Task<IResult> HandleGetTile(
        [AsParameters] CogTileRouteParameters route,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var tileService = context.RequestServices.GetRequiredService<CogTileEndpointService>();
        return tileService.HandleTileAsync(
            new CogTileRouteInput
            {
                Context = context,
                Id = route.Id,
                TileMatrixSetId = route.Tms,
                Z = route.Z,
                X = route.X,
                Y = route.Y,
                Format = route.Format
            },
            cancellationToken);
    }

    internal sealed class CogTileRouteParameters
    {
        public long Id { get; init; }

        public string Tms { get; init; } = string.Empty;

        public int Z { get; init; }

        public int X { get; init; }

        public int Y { get; init; }

        public string Format { get; init; } = string.Empty;
    }

    private static async Task<IResult> HandleRegister(
        RegisterCogRequest request,
        HttpContext context)
    {
        if (request is null)
        {
            return TypedResults.BadRequest("Request body is required.");
        }
        if (!request.IsValid(out var error))
        {
            return TypedResults.BadRequest(error);
        }

        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        if (await FindLayerProblemAsync(graphProvider, context, request.LayerId).ConfigureAwait(false) is { } layerProblem)
        {
            return layerProblem;
        }

        var registrationRequest = ToRegistrationRequest(request);
        return await FindUnservableSourceProblemAsync(context, registrationRequest).ConfigureAwait(false)
            ?? await StoreRegistrationAsync(context, registrationRequest).ConfigureAwait(false);
    }

    private static async Task<IResult> StoreRegistrationAsync(HttpContext context, CogRegistrationRequest registrationRequest)
    {
        var store = context.RequestServices.GetRequiredService<ICogStore>();
        CogRegistration registration;
        try
        {
            registration = await store.RegisterAsync(registrationRequest, context.RequestAborted);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is not null &&
            ex.Message.Contains("already registered", StringComparison.Ordinal))
        {
            return TypedResults.Conflict(DuplicateRegistrationMessage);
        }

        var logger = context.RequestServices.GetRequiredService<ILogger<CogEndpointsLog>>();
        var providerName = registration.Provider.ToString();
        CogLog.CogRegistered(logger, registration.Name, registration.Id, registration.LayerId,
            providerName, registration.Bucket, registration.ObjectKey);
        return Results.Json(ToResponse(registration), CogJsonContext.Default.CogRegistrationResponse, statusCode: 201);
    }

    private static CogRegistrationRequest ToRegistrationRequest(RegisterCogRequest request) => new()
    {
        LayerId = request.LayerId,
        Name = request.Name,
        Description = request.Description,
        Provider = request.Provider,
        Bucket = request.Bucket,
        ObjectKey = request.ObjectKey
    };

    private static async Task<IResult?> FindUnservableSourceProblemAsync(
        HttpContext context,
        CogRegistrationRequest registrationRequest)
    {
        var sourceCheck = context.RequestServices.GetRequiredService<CogRegistrationSourceCheck>();
        if (await sourceCheck.FindUnservableSourceAsync(registrationRequest, context.RequestAborted).ConfigureAwait(false) is not { } unservable)
        {
            return null;
        }

        return await context.RequestServices.GetRequiredService<CogUnsupportedProblemWriter>()
            .CreateAsync(context, unservable, StatusCodes.Status422UnprocessableEntity)
            .ConfigureAwait(false);
    }

    private static async Task<IResult> HandleList(HttpContext context, int? layerId = null)
    {
        if (layerId is not { } storageLayerId)
        {
            return TypedResults.BadRequest("Query parameter 'layerId' is required.");
        }

        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        if (CogPublicationBinding.IsLayerIndexOnly(snapshot, storageLayerId))
        {
            return TypedResults.BadRequest(StorageLayerIdRequiredMessage);
        }

        var store = context.RequestServices.GetRequiredService<ICogStore>();
        var registrations = await store.ListByLayerAsync(storageLayerId, context.RequestAborted).ConfigureAwait(false);
        var logger = context.RequestServices.GetRequiredService<ILogger<CogEndpointsLog>>();
        CogLog.CogListRetrieved(logger, registrations.Length);
        var responses = registrations.Select(ToResponse).ToArray();
        return Results.Json(responses, CogJsonContext.Default.CogRegistrationResponseArray);
    }

    private static async Task<IResult> HandleGet(
        long id,
        [FromServices] ICogStore store,
        CancellationToken cancellationToken)
    {
        var registration = await store.GetAsync(id, cancellationToken);
        if (registration == null)
        {
            return TypedResults.NotFound();
        }

        return Results.Json(ToResponse(registration), CogJsonContext.Default.CogRegistrationResponse);
    }

    private static async Task<IResult> HandleDelete(
        long id,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var store = context.RequestServices.GetRequiredService<ICogStore>();
        var cache = context.RequestServices.GetRequiredService<IMemoryCache>();
        var logger = context.RequestServices.GetRequiredService<ILogger<CogEndpointsLog>>();
        var existing = await store.GetAsync(id, cancellationToken);
        var deleted = await store.UnregisterAsync(id, cancellationToken);
        if (!deleted)
        {
            return TypedResults.NotFound();
        }

        if (existing is not null)
        {
            RemoveCachedMetadata(cache, existing, context);
        }

        CogLog.CogUnregistered(logger, id);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> HandleRefresh(
        long id,
        HttpContext context,
        [FromServices] ICogStore store,
        [FromServices] IEnumerable<ICloudRangeReader> rangeReaders,
        [FromServices] ICogMetadataReader metadataReader,
        IMemoryCache cache,
        ILogger<CogEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var registration = await store.GetAsync(id, cancellationToken);
        if (registration == null)
        {
            return TypedResults.NotFound();
        }

        var reader = rangeReaders.FirstOrDefault(r => r.Provider == registration.Provider);
        if (reader == null)
        {
            return TypedResults.BadRequest($"No range reader configured for provider {registration.Provider}.");
        }

        var refreshProviderName = registration.Provider.ToString();
        CogLog.MetadataScanStarted(logger, id, refreshProviderName, registration.Bucket, registration.ObjectKey);

        try
        {
            var objectMetadata = await reader.GetObjectMetadataAsync(
                registration.Bucket, registration.ObjectKey, cancellationToken);
            if (objectMetadata.SizeBytes <= 0 || string.IsNullOrWhiteSpace(objectMetadata.ETag))
            {
                throw new InvalidDataException("COG metadata refresh requires a non-empty object with an ETag.");
            }

            var metadata = await metadataReader.ReadMetadataAsync(
                new CogPinnedRangeReader(reader, objectMetadata.ETag),
                registration.Bucket,
                registration.ObjectKey,
                cancellationToken);

            // Warn about unsupported compression
            if (!TileDecompressor.IsSupported(metadata.Compression))
            {
                CogLog.UnsupportedCompression(logger, metadata.Compression, id);
            }

            var ifdCache = metadata.OverviewLevels.Length > 0
                ? CogIfdCacheSerializer.Serialize(objectMetadata.ETag, objectMetadata.SizeBytes, metadata.OverviewLevels)
                : null;
            await store.UpdateMetadataAsync(id, metadata, ifdCache, cancellationToken);

            // Evict stale tile-resolver metadata cache so the next tile request
            // picks up the freshly-scanned IFD offsets and extent.
            RemoveCachedMetadata(cache, registration, context);

            CogLog.MetadataScanCompleted(logger, id, metadata.Width, metadata.Height, metadata.BandCount, metadata.OverviewLevels.Length);

            var updated = await store.GetAsync(id, cancellationToken);
            return Results.Json(ToResponse(updated!), CogJsonContext.Default.CogRegistrationResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional catch-all: this is the request-handling boundary for the COG metadata
        // scan endpoint; the failure is logged and mapped to a generic error response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CogLog.MetadataScanFailed(logger, ex, id);
            return StandardErrorHelpers.CreateInternalServerError(context, "Metadata scan failed for the specified COG.");
        }
    }

    private static void RemoveCachedMetadata(IMemoryCache cache, CogRegistration registration, HttpContext context)
        => cache.Remove(CogTileResolver.MetadataCacheKey(
            registration,
            TenantScopeHelpers.ResolveRequestTenantId(context),
            context.RequestServices?.GetService<ISchemaContext>()?.CurrentSchema ?? SchemaContext.AmbientCurrentSchema));

    private static async Task<IResult?> FindLayerProblemAsync(
        IMetadataV2GraphProvider graphProvider,
        HttpContext context,
        int layerId)
    {
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        if (CogPublicationBinding.Resolve(snapshot, layerId, tenantId) is not null)
        {
            return null;
        }

        return CogPublicationBinding.IsLayerIndexOnly(snapshot, layerId)
            ? TypedResults.BadRequest(StorageLayerIdRequiredMessage)
            : TypedResults.NotFound("Layer not found.");
    }

    private static CogRegistrationResponse ToResponse(CogRegistration reg) => new()
    {
        Id = reg.Id,
        LayerId = reg.LayerId,
        Name = reg.Name,
        Description = reg.Description,
        Provider = reg.Provider.ToString(),
        Bucket = reg.Bucket,
        ObjectKey = reg.ObjectKey,
        Width = reg.Metadata?.Width,
        Height = reg.Metadata?.Height,
        BandCount = reg.Metadata?.BandCount,
        Srid = reg.Metadata?.Srid,
        Compression = reg.Metadata?.Compression,
        OverviewLevelCount = reg.Metadata?.OverviewLevels.Length,
        ETag = reg.ObjectETag,
        MetadataScannedAt = reg.MetadataScannedAt,
        CreatedAt = reg.CreatedAt
    };

}
