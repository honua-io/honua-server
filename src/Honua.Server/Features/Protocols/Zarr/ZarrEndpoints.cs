// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Protocols.Zarr.Models;
using Microsoft.AspNetCore.Mvc;

using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Server.Features.Protocols.Zarr;

internal sealed class ZarrEndpointsLog;

internal static class ZarrEndpoints
{
    private const string DuplicateRegistrationMessage =
        "A Zarr store with the same layer, provider, bucket, and root path is already registered.";

    private const string StorageLayerIdRequiredMessage =
        "Zarr registrations must target a storage layer ID, not a service-local layer index.";

    public static void MapZarrEndpoints(
        this IEndpointRouteBuilder endpoints,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.All;

        if (plane.IncludesAdmin)
        {
            MapZarrAdminEndpoints(endpoints);
        }

        if (plane.IncludesPublic)
        {
            MapZarrTileEndpoints(endpoints);
        }
    }

    private static void MapZarrAdminEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/zarr-stores")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Zarr Stores")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        var register = AdminHttpOperationRouteBinding.ForOperate("admin.zarr-stores.register", "/zarr-stores");
        group.MapMethods(register.RoutePattern, register.Methods, HandleRegister)
            .WithAdminOperation(register.Definition)
            .WithDisplayName("Register Zarr Store")
            .WithSummary("Register a Zarr coverage store for read-only serving");

        group.MapGet("/", HandleList)
            .WithDisplayName("List Zarr Stores")
            .WithSummary("List registered Zarr stores for a layer");

        group.MapGet("/{id:long}", HandleGet)
            .WithDisplayName("Get Zarr Store")
            .WithSummary("Get registration details for a Zarr store");

        var unregister = AdminHttpOperationRouteBinding.ForOperate("admin.zarr-stores.unregister", "/zarr-stores", "/{id:long}");
        group.MapMethods(unregister.RoutePattern, unregister.Methods, HandleDelete)
            .WithAdminOperation(unregister.Definition)
            .WithDisplayName("Unregister Zarr Store")
            .WithSummary("Unregister a Zarr store");

        var refresh = AdminHttpOperationRouteBinding.ForOperate("admin.zarr-stores.refresh", "/zarr-stores", "/{id:long}/refresh");
        group.MapMethods(refresh.RoutePattern, refresh.Methods, HandleRefresh)
            .WithAdminOperation(refresh.Definition)
            .WithDisplayName("Refresh Zarr Metadata")
            .WithSummary("Re-scan Zarr metadata from the backing store");
    }

    private static void MapZarrTileEndpoints(IEndpointRouteBuilder endpoints)
    {
        // Public datacube tile serving (Shape B): bind a registered Zarr
        // coverage slice (z/x/y + time + elevation + variable) to a PNG map tile.
        // Read-only; does not advertise an OGC conformance class, so it leaves the
        // CITE tile surfaces untouched.
        var tiles = endpoints.MapGroup("/api/v{version:apiVersion}/datacubes/{layerId:int}/tiles")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Datacubes", "Tiles");

        tiles.MapGet("/{tileMatrixSetId}/{z:int}/{x:int}/{y:int}", HandleDatacubeTile)
            .WithDisplayName("Datacube Tile")
            .WithSummary("Render a registered Zarr coverage slice as a PNG map tile");

        tiles.MapGet("/{tileMatrixSetId}/{z:int}/{x:int}/{y:int}/plan", HandleDatacubeTilePlan)
            .WithDisplayName("Datacube Tile Plan")
            .WithSummary("Explain store selection, chunk ranges, and byte estimates for a Zarr tile request");

        var datacubes = endpoints.MapGroup("/api/v{version:apiVersion}/datacubes/{layerId:int}")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Datacubes", "Tiles");

        datacubes.MapGet("/plan", HandleDatacubeWindowPlan)
            .WithDisplayName("Datacube Window Plan")
            .WithSummary("Explain store selection, chunk ranges, and byte estimates for a Zarr window request");
    }

    private static Task<IResult> HandleDatacubeTile(
        HttpContext context,
        int layerId,
        string tileMatrixSetId,
        int z,
        int x,
        int y,
        [FromServices] IZarrTileService tileService,
        CancellationToken cancellationToken)
        => tileService.HandleAsync(context, layerId, tileMatrixSetId, z, x, y, cancellationToken);

    private static Task<IResult> HandleDatacubeTilePlan(
        HttpContext context,
        [FromServices] IZarrTileService tileService,
        CancellationToken cancellationToken)
    {
        var routeValues = context.Request.RouteValues;
        var target = new ZarrTileRouteTarget
        {
            LayerId = Convert.ToInt32(routeValues["layerId"], System.Globalization.CultureInfo.InvariantCulture),
            TileMatrixSetId = routeValues["tileMatrixSetId"]?.ToString() ?? string.Empty,
            Z = Convert.ToInt32(routeValues["z"], System.Globalization.CultureInfo.InvariantCulture),
            X = Convert.ToInt32(routeValues["x"], System.Globalization.CultureInfo.InvariantCulture),
            Y = Convert.ToInt32(routeValues["y"], System.Globalization.CultureInfo.InvariantCulture),
        };
        return tileService.HandleTilePlanAsync(context, target, cancellationToken);
    }

    private static Task<IResult> HandleDatacubeWindowPlan(
        HttpContext context,
        [FromServices] IZarrTileService tileService,
        CancellationToken cancellationToken)
    {
        var layerId = Convert.ToInt32(context.Request.RouteValues["layerId"], System.Globalization.CultureInfo.InvariantCulture);
        return tileService.HandleWindowPlanAsync(context, layerId, cancellationToken);
    }

    private static async Task<IResult> HandleRegister(
        HttpContext context,
        RegisterZarrRequest request,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IZarrStore store)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<ZarrEndpointsLog>>();
        var cancellationToken = context.RequestAborted;
        if (request is null)
        {
            return TypedResults.BadRequest("Request body is required.");
        }
        if (!request.IsValid(out var error))
        {
            return TypedResults.BadRequest(error);
        }

        if (await FindLayerProblemAsync(graphProvider, context, request.LayerId).ConfigureAwait(false) is { } layerProblem)
        {
            return layerProblem;
        }

        ZarrRegistration registration;
        try
        {
            registration = await store.RegisterAsync(new ZarrRegistrationRequest
            {
                LayerId = request.LayerId,
                Name = request.Name,
                Description = request.Description,
                Provider = request.Provider,
                Bucket = request.Bucket,
                RootPath = request.RootPath
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already registered", StringComparison.Ordinal))
        {
            return TypedResults.Conflict(DuplicateRegistrationMessage);
        }

        var providerName = registration.Provider.ToString();
        ZarrLog.ZarrRegistered(
            logger,
            registration.Name,
            registration.Id,
            registration.LayerId,
            providerName,
            registration.Bucket,
            registration.RootPath);

        return Results.Json(ToResponse(registration), ZarrJsonContext.Default.ZarrRegistrationResponse, statusCode: 201);
    }

    private static async Task<IResult> HandleList(
        [FromServices] IZarrStore store,
        ILogger<ZarrEndpointsLog> logger,
        int? layerId = null,
        CancellationToken cancellationToken = default)
    {
        if (!layerId.HasValue)
        {
            return TypedResults.BadRequest("Query parameter 'layerId' is required.");
        }

        var registrations = await store.ListByLayerAsync(layerId.Value, cancellationToken).ConfigureAwait(false);
        ZarrLog.ZarrListRetrieved(logger, registrations.Length);
        var responses = registrations.Select(ToResponse).ToArray();
        return Results.Json(responses, ZarrJsonContext.Default.ZarrRegistrationResponseArray);
    }

    private static async Task<IResult> HandleGet(
        long id,
        [FromServices] IZarrStore store,
        CancellationToken cancellationToken)
    {
        var registration = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (registration is null)
        {
            return TypedResults.NotFound();
        }
        return Results.Json(ToResponse(registration), ZarrJsonContext.Default.ZarrRegistrationResponse);
    }

    private static async Task<IResult> HandleDelete(
        long id,
        [FromServices] IZarrStore store,
        ILogger<ZarrEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var deleted = await store.UnregisterAsync(id, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            return TypedResults.NotFound();
        }
        ZarrLog.ZarrUnregistered(logger, id);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> HandleRefresh(
        long id,
        HttpContext context,
        [FromServices] IZarrStore store,
        [FromServices] IEnumerable<ICloudRangeReader> rangeReaders,
        [FromServices] ZarrMetadataExtractor metadataReader,
        ILogger<ZarrEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var registration = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (registration is null)
        {
            return TypedResults.NotFound();
        }

        var reader = rangeReaders.FirstOrDefault(r => r.Provider == registration.Provider);
        if (reader is null)
        {
            return TypedResults.BadRequest($"No range reader configured for provider {registration.Provider}.");
        }

        var refreshProviderName = registration.Provider.ToString();
        ZarrLog.MetadataScanStarted(
            logger,
            id,
            refreshProviderName,
            registration.Bucket,
            registration.RootPath);

        var scan = new ZarrRefreshScan
        {
            Registration = registration,
            Reader = reader,
            Store = store,
            Extractor = metadataReader,
            Logger = logger,
        };
        return await RescanWithErrorMappingAsync(scan, context, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> RescanWithErrorMappingAsync(
        ZarrRefreshScan scan,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var (id, logger) = (scan.Registration.Id, scan.Logger);
        try
        {
            var updated = await RescanAsync(scan, cancellationToken).ConfigureAwait(false);
            return Results.Json(ToResponse(updated), ZarrJsonContext.Default.ZarrRegistrationResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            ZarrLog.MetadataScanFailed(logger, ex, id);
            return TypedResults.BadRequest("Zarr metadata is invalid.");
        }
        catch (ZarrSubsetValidationException ex)
        {
            ZarrLog.MetadataScanFailed(logger, ex, id);
            return TypedResults.BadRequest(ex.Message);
        }
        // Intentional broad catch: this is the request-handling boundary for the Zarr metadata scan
        // endpoint; unexpected failures are logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ZarrLog.MetadataScanFailed(logger, ex, id);
            return StandardErrorHelpers.CreateInternalServerError(context, "Metadata scan failed for the specified Zarr store.");
        }
    }

    // Cached metadata from an older root version is dropped before scanning, so a failed rescan of a
    // rewritten root leaves the store unservable rather than serving the previous root's layout.
    internal static async Task<ZarrRegistration> RescanAsync(ZarrRefreshScan scan, CancellationToken cancellationToken)
    {
        var (registration, reader, store, extractor) = (scan.Registration, scan.Reader, scan.Store, scan.Extractor);
        var rootVersion = await ZarrRootVersion
            .ResolveAsync(reader, new ZarrStoreRoot(registration.Bucket, registration.RootPath), cancellationToken)
            .ConfigureAwait(false);
        await store
            .InvalidateMetadataIfRootVersionChangedAsync(
                new ZarrRootVersionChange(registration.Id, registration.RootVersion, rootVersion), cancellationToken)
            .ConfigureAwait(false);

        var metadata = await extractor
            .ReadMetadataAsync(reader, registration.Bucket, registration.RootPath, cancellationToken)
            .ConfigureAwait(false);
        metadata = PreserveDerivedAxes(registration.Metadata ?? registration.RetainedMetadata, metadata);
        var applied = await store
            .UpdateMetadataAsync(new ZarrMetadataUpdate(registration.Id, metadata, rootVersion), cancellationToken)
            .ConfigureAwait(false);
        if (applied)
        {
            ZarrLog.MetadataScanCompleted(scan.Logger, registration.Id, metadata.Arrays.Length, metadata.Srid);
        }
        else
        {
            ZarrLog.MetadataScanSuperseded(scan.Logger, registration.Id);
        }

        return await store.GetAsync(registration.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Zarr registration {registration.Id} was removed during refresh.");
    }

    // Vertical axes are retained whenever the refreshed files omit them. Georeferencing and time are
    // retained only for stores enriched from a multidimensional source; other stores follow their files.
    internal static ZarrStoreMetadata PreserveDerivedAxes(ZarrStoreMetadata? previous, ZarrStoreMetadata refreshed)
    {
        if (previous is null || FindPrimaryArray(refreshed) is not { } primary)
        {
            return refreshed;
        }

        var withAxes = refreshed with { Axes = MergeMatchingDerivedAxes(previous.Axes, refreshed.Axes, primary) };
        return previous.EnrichedFromSource ? RetainSourceEnrichment(previous, withAxes, primary) : withAxes;
    }

    private static ZarrStoreMetadata RetainSourceEnrichment(
        ZarrStoreMetadata previous,
        ZarrStoreMetadata refreshed,
        ZarrArrayMetadata primary)
    {
        var spatialXDim = refreshed.SpatialXDimension ?? MatchExistingDimension(primary, previous.SpatialXDimension);
        var spatialYDim = refreshed.SpatialYDimension ?? MatchExistingDimension(primary, previous.SpatialYDimension);
        var temporalDim = refreshed.TemporalDimension ?? MatchExistingDimension(primary, previous.TemporalDimension);
        var preserveGeoreferencing = ShouldPreserveGeoreferencing(previous, refreshed, (primary, spatialXDim, spatialYDim));

        // Files that hold a time axis the reader did not resolve may hold other times than the source had.
        var retainedTemporal = refreshed.TemporalDimension is null && !HasCoordinateArray(refreshed, temporalDim)
            ? MatchTemporalExtent(previous.Temporal, primary, temporalDim)
            : null;

        return refreshed with
        {
            Srid = preserveGeoreferencing ? previous.Srid : refreshed.Srid,
            Extent = preserveGeoreferencing ? previous.Extent : refreshed.Extent,
            SpatialXDimension = spatialXDim,
            SpatialYDimension = spatialYDim,
            TemporalDimension = temporalDim,
            Temporal = refreshed.Temporal ?? retainedTemporal,
            YAxisAscending = preserveGeoreferencing ? previous.YAxisAscending : refreshed.YAxisAscending,
            EnrichedFromSource = preserveGeoreferencing || retainedTemporal is not null,
        };
    }

    private static ZarrArrayMetadata? FindPrimaryArray(ZarrStoreMetadata metadata)
        => metadata.Arrays.FirstOrDefault(array =>
            string.Equals(array.Name, metadata.PrimaryVariable, StringComparison.Ordinal))
            ?? metadata.Arrays.FirstOrDefault();

    private static bool ShouldPreserveGeoreferencing(
        ZarrStoreMetadata previous,
        ZarrStoreMetadata refreshed,
        (ZarrArrayMetadata Primary, string? XDim, string? YDim) target)
    {
        if (refreshed.Srid > 0 || previous.Srid <= 0 || !IsUnsetOrPixelFallbackExtent(refreshed))
        {
            return false;
        }

        var previousPrimary = FindPrimaryArray(previous);
        if (previousPrimary is null)
        {
            return false;
        }

        var previousSize = TryResolveSpatialSize(previousPrimary, previous.SpatialXDimension, previous.SpatialYDimension);
        var currentSize = TryResolveSpatialSize(target.Primary, target.XDim, target.YDim);
        return previousSize is { } prev && currentSize is { } curr && prev == curr;
    }

    // The reader sizes its fallback extent from the first array, which need not be the primary one.
    private static bool IsUnsetOrPixelFallbackExtent(ZarrStoreMetadata refreshed)
    {
        var (extent, sizingArray) = (refreshed.Extent, refreshed.Arrays[0]);
        if (extent.Srid is > 0)
        {
            return false;
        }

        if (extent.XMax <= extent.XMin || extent.YMax <= extent.YMin)
        {
            return true;
        }

        var fallbackWidth = sizingArray.Shape.Length >= 1 ? sizingArray.Shape[^1] : 0;
        var fallbackHeight = sizingArray.Shape.Length >= 2 ? sizingArray.Shape[^2] : 0;
        return NumericTolerance.NearlyEqual(extent.XMin, 0d)
            && NumericTolerance.NearlyEqual(extent.YMin, 0d)
            && NumericTolerance.NearlyEqual(extent.XMax, fallbackWidth)
            && NumericTolerance.NearlyEqual(extent.YMax, fallbackHeight);
    }

    private static (int Width, int Height)? TryResolveSpatialSize(
        ZarrArrayMetadata primary,
        string? xDimName,
        string? yDimName)
    {
        var xIndex = FindDimensionIndex(primary, xDimName);
        var yIndex = FindDimensionIndex(primary, yDimName);
        if (xIndex < 0 && primary.Shape.Length >= 1)
        {
            xIndex = primary.Shape.Length - 1;
        }

        if (yIndex < 0 && primary.Shape.Length >= 2)
        {
            yIndex = primary.Shape.Length - 2;
        }

        return xIndex >= 0 && yIndex >= 0 && xIndex < primary.Shape.Length && yIndex < primary.Shape.Length
            ? (primary.Shape[xIndex], primary.Shape[yIndex])
            : null;
    }

    private static ZarrAxis[] MergeMatchingDerivedAxes(
        ZarrAxis[] priorAxes,
        ZarrAxis[] refreshedAxes,
        ZarrArrayMetadata primary)
    {
        if (priorAxes.Length == 0)
        {
            return refreshedAxes;
        }

        var merged = new List<ZarrAxis>(refreshedAxes);
        foreach (var axis in priorAxes)
        {
            if (merged.Any(existing => string.Equals(existing.Name, axis.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var dimIndex = FindDimensionIndex(primary, axis.Name);
            if (dimIndex >= 0 && dimIndex < primary.Shape.Length && primary.Shape[dimIndex] == axis.Count)
            {
                merged.Add(axis);
            }
        }

        return merged.Count == refreshedAxes.Length ? refreshedAxes : [.. merged];
    }

    private static bool HasCoordinateArray(ZarrStoreMetadata metadata, string? dimensionName)
        => dimensionName is not null && metadata.Arrays.Any(array =>
            array.Shape.Length == 1
            && string.Equals(array.Name[(array.Name.LastIndexOf('/') + 1)..], dimensionName, StringComparison.OrdinalIgnoreCase));

    private static string? MatchExistingDimension(ZarrArrayMetadata primary, string? dimensionName)
        => FindDimensionIndex(primary, dimensionName) >= 0 ? dimensionName : null;

    private static TemporalExtent? MatchTemporalExtent(
        TemporalExtent? previous,
        ZarrArrayMetadata primary,
        string? temporalDimension)
    {
        if (previous is null)
        {
            return null;
        }

        var dimIndex = FindDimensionIndex(primary, temporalDimension);
        if (dimIndex < 0 || dimIndex >= primary.Shape.Length)
        {
            return null;
        }

        return previous.StepCount > 0 && primary.Shape[dimIndex] != previous.StepCount
            ? null
            : previous;
    }

    private static int FindDimensionIndex(ZarrArrayMetadata primary, string? dimensionName)
        => string.IsNullOrWhiteSpace(dimensionName)
            ? -1
            : Array.FindIndex(primary.DimensionNames, name => string.Equals(name, dimensionName, StringComparison.OrdinalIgnoreCase));

    internal sealed record ZarrRefreshScan
    {
        public required ZarrRegistration Registration { get; init; }
        public required ICloudRangeReader Reader { get; init; }
        public required IZarrStore Store { get; init; }
        public required ZarrMetadataExtractor Extractor { get; init; }
        public required ILogger Logger { get; init; }
    }

    internal static async Task<IResult?> FindLayerProblemAsync(
        IMetadataV2GraphProvider graphProvider,
        HttpContext context,
        int layerId)
    {
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        if (ZarrPublicationScope.HasVisibleStoragePublications(snapshot, layerId, tenantId))
        {
            return null;
        }

        return CogPublicationBinding.IsLayerIndexOnly(snapshot, layerId)
            ? TypedResults.BadRequest(StorageLayerIdRequiredMessage)
            : TypedResults.NotFound("Layer not found.");
    }

    private static ZarrRegistrationResponse ToResponse(ZarrRegistration registration)
    {
        ZarrVariableSummary[]? variables = null;
        if (registration.Metadata is { } metadata)
        {
            variables = metadata.Arrays.Select(a => new ZarrVariableSummary
            {
                Name = a.Name,
                Shape = a.Shape,
                Chunks = a.Chunks,
                DataType = a.DataType,
                Compressor = a.Compressor,
                DimensionNames = a.DimensionNames
            }).ToArray();
        }

        return new ZarrRegistrationResponse
        {
            Id = registration.Id,
            LayerId = registration.LayerId,
            Name = registration.Name,
            Description = registration.Description,
            Provider = registration.Provider.ToString(),
            Bucket = registration.Bucket,
            RootPath = registration.RootPath,
            ZarrFormat = registration.Metadata is null ? null : (int)registration.Metadata.ZarrFormat,
            Srid = registration.Metadata?.Srid,
            VariableCount = registration.Metadata?.Arrays.Length,
            PrimaryVariable = registration.Metadata?.PrimaryVariable,
            Variables = variables,
            MetadataScannedAt = registration.MetadataScannedAt,
            CreatedAt = registration.CreatedAt
        };
    }
}
