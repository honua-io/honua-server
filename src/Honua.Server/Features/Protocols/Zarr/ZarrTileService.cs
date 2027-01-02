// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.Server.Features.Protocols.Zarr.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Protocols.Zarr;

internal readonly record struct ZarrTileRouteTarget
{
    public required int LayerId { get; init; }
    public required string TileMatrixSetId { get; init; }
    public required int Z { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
}

internal interface IZarrTileService
{
    Task<IResult> HandleAsync(
        HttpContext context,
        int layerId,
        string tileMatrixSetId,
        int z,
        int x,
        int y,
        CancellationToken cancellationToken);

    Task<IResult> HandleTilePlanAsync(
        HttpContext context,
        ZarrTileRouteTarget target,
        CancellationToken cancellationToken);

    Task<IResult> HandleWindowPlanAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken);
}

internal sealed partial class ZarrTileService : IZarrTileService
{
    private const long MaxTileSliceBytes = 4L * 1024L * 1024L;
    private static readonly TileLimits DefaultTileLimits = new();
    internal static readonly ZarrSubsetReadLimits TileSubsetLimits = new(
        MaxOutputBytes: ZarrTileSlicePlanner.MaxReadBytesWithMargin(MaxTileSliceBytes),
        MaxChunkBytes: 16L * 1024L * 1024L,
        MaxWorkingSetBytes: 32L * 1024L * 1024L);

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly ILayerAccessAuthorizer _layerAccessAuthorizer;
    private readonly IZarrStore _store;
    private readonly ZarrSubsetReader _subsetReader;
    private readonly IEnumerable<ICloudRangeReader> _rangeReaders;
    private readonly ITileMatrixSetRegistry _tileMatrixSets;
    private readonly ILogger<ZarrEndpointsLog> _logger;
    private readonly IOptions<LimitsOptions>? _limitsOptions;

    public ZarrTileService(
        IMetadataV2GraphProvider graphProvider,
        ILayerAccessAuthorizer layerAccessAuthorizer,
        IZarrStore store,
        ZarrSubsetReader subsetReader,
        IEnumerable<ICloudRangeReader> rangeReaders,
        ITileMatrixSetRegistry tileMatrixSets,
        ILogger<ZarrEndpointsLog> logger,
        IOptions<LimitsOptions>? limitsOptions = null)
    {
        _graphProvider = graphProvider;
        _layerAccessAuthorizer = layerAccessAuthorizer;
        _store = store;
        _subsetReader = subsetReader;
        _rangeReaders = rangeReaders;
        _tileMatrixSets = tileMatrixSets;
        _logger = logger;
        _limitsOptions = limitsOptions;
    }

    public async Task<IResult> HandleAsync(
        HttpContext context,
        int layerId,
        string tileMatrixSetId,
        int z,
        int x,
        int y,
        CancellationToken cancellationToken)
    {
        if (x < 0 || y < 0 || z < 0)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Tile coordinates must be non-negative.");
        }

        var (minZoom, maxZoom) = ResolveSupportedZoomRange(context);
        if (z < minZoom || z > maxZoom)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Zoom level {z.ToString(CultureInfo.InvariantCulture)} is outside supported range ({minZoom.ToString(CultureInfo.InvariantCulture)}-{maxZoom.ToString(CultureInfo.InvariantCulture)}).");
        }

        var denied = await AuthorizeStorageLayerAsync(context, layerId, cancellationToken).ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        var boundRender = BindRenderParameters(context.Request.Query);
        if (boundRender.Error is { } bindError) return RasterRenderHttp.CreateBadRequest(context, bindError);
        var renderSpec = boundRender.Spec!;

        var registrations = await _store.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var storeResolution = ZarrTilePlanBuilder.SelectStore(registrations, GetQueryValue(context, "storeId"));
        if (storeResolution.Selected is not { Metadata: not null } servable)
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                storeResolution.Refusal?.Message ?? "No servable Zarr coverage is registered for this layer.");
        }

        var metadata = servable.Metadata;
        if (!_tileMatrixSets.TryGetGeometry(tileMatrixSetId, maxZoom, out var geometry))
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Tile matrix set '{tileMatrixSetId}' is not supported.");
        }

        // Cross-CRS reprojection of the tile window is deferred.
        if (geometry.Srid != metadata.Srid)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Tile matrix set '{tileMatrixSetId}' (EPSG:{geometry.Srid.ToString(CultureInfo.InvariantCulture)}) does not match the coverage CRS (EPSG:{metadata.Srid.ToString(CultureInfo.InvariantCulture)}). Request a matching gridset.");
        }

        if (geometry.FindLevel(z) is not { } gridLevel)
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Tile level {z.ToString(CultureInfo.InvariantCulture)} is not part of '{tileMatrixSetId}'.");
        }

        if (x >= gridLevel.MatrixWidth || y >= gridLevel.MatrixHeight)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Tile coordinates (x={x.ToString(CultureInfo.InvariantCulture)}, y={y.ToString(CultureInfo.InvariantCulture)}) are out of range for zoom level {z.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (geometry.GetTileBounds(x, y, z) is not { } bounds)
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Tile level {z.ToString(CultureInfo.InvariantCulture)} is not part of '{tileMatrixSetId}'.");
        }

        var variable = GetQueryValue(context, "variable");
        var filters = ParseAxisFilters(context);
        if (filters.Error is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, filters.Error);
        }

        var tileBounds = new ZarrTileBounds(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax);
        var planned = PlanTileSlice(context, metadata, (variable, tileBounds, filters, renderSpec));
        if (planned.Plan is not { } slice)
        {
            if (planned.Error is { } message && message.Contains("does not intersect", StringComparison.Ordinal))
            {
                return Results.NoContent();
            }

            return StandardErrorHelpers.CreateBadRequest(context, planned.Error ?? "The tile could not be resolved against the coverage.");
        }

        if (ValidateSliceRenderSpec(renderSpec, slice!.Plan.Array.DataType) is { } ruleError)
            return RasterRenderHttp.CreateBadRequest(context, ruleError);

        var (admissionLease, admissionError) = TryAdmitSlice(context, slice!);
        if (admissionError is not null)
        {
            return admissionError;
        }

        using var admissionScope = admissionLease;
        var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(context, "zarr.tile", cancellationToken)
            .ConfigureAwait(false);
        if (heavyError is not null)
        {
            return heavyError;
        }

        using var heavyScope = heavyLease;
        var rangeReader = _rangeReaders.FirstOrDefault(reader => reader.Provider == servable.Provider);
        if (rangeReader is null)
        {
            return StandardErrorHelpers.CreateInternalServerError(context, "The storage backend for this coverage is not configured.");
        }

        ZarrSubsetResult result;
        try
        {
            result = await _subsetReader.ReadSubsetAsync(
                    new ZarrSubsetReadParameters
                    {
                        Reader = rangeReader,
                        Bucket = servable.Bucket,
                        RootPath = servable.RootPath,
                        Metadata = metadata,
                        Request = slice!.Plan.Request,
                        Limits = TileSubsetLimits,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ZarrSubsetValidationException ex)
        {
            return StandardErrorHelpers.CreateBadRequest(context, ex.Message);
        }
        catch (InvalidDataException)
        {
            return StandardErrorHelpers.CreateInternalServerError(context, "The Zarr store returned invalid data for this tile.");
        }

        return FinalizeTileResponse(
            context,
            new ZarrTileResponseMeta
            {
                Registration = servable,
                Slice = slice,
                LayerId = layerId,
                TileMatrixSetId = tileMatrixSetId,
                Z = z,
                X = x,
                Y = y,
                Variable = result.Variable,
                Datetime = GetQueryValue(context, "datetime"),
                VerticalIndex = filters.VerticalIndex,
                RenderSpec = renderSpec,
            },
            result);
    }

    private async Task<IResult?> AuthorizeStorageLayerAsync(HttpContext context, int layerId, CancellationToken cancellationToken)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
        var publications = ZarrPublicationScope.ResolveVisibleStoragePublications(snapshot, layerId, tenantId);
        if (publications.IsDefaultOrEmpty)
        {
            return StandardErrorHelpers.CreateForbidden(context, "Access to this resource is forbidden.");
        }

        return await LayerIndexPublicationAuthorizer.AuthorizeEachQueryAsync(
                context,
                new PublicationAuthTarget(snapshot, _layerAccessAuthorizer, publications),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static (RasterAdmissionDecision? Lease, IResult? Error) TryAdmitSlice(HttpContext context, ZarrTileSlicePlan slice)
        => RasterAdmissionHttpResults.TryAdmit(
            context,
            EstimateTileRead(slice.Plan));

    private static Func<ZarrCoverageSubsetPlan, bool>? ResolveMarginReadBudget(HttpContext context)
        => context.RequestServices?.GetService(typeof(IRasterAdmissionPolicy)) is IRasterAdmissionPolicy policy
            ? plan => policy.Estimate(EstimateTileRead(plan)).IsAdmitted
            : null;

    private static RasterWorkEstimate EstimateTileRead(ZarrCoverageSubsetPlan plan)
        => RasterWorkEstimators.ForZarrSubset(plan, RasterSurface.Zarr, "datacube-tile");

    private (int MinZoom, int MaxZoom) ResolveSupportedZoomRange(HttpContext context)
    {
        var options = _limitsOptions
            ?? context.RequestServices?.GetService(typeof(IOptions<LimitsOptions>)) as IOptions<LimitsOptions>;
        var tileLimits = options?.Value?.Tiles ?? DefaultTileLimits;
        var maxZoom = Math.Clamp(tileLimits.MaxTileZoom, 0, TileMath.MaxSupportedZoomLevel);
        var minZoom = Math.Clamp(tileLimits.MinTileZoom, 0, maxZoom);
        return (minZoom, maxZoom);
    }

    private static ZarrTileSlicePlanResult PlanTileSlice(
        HttpContext context,
        ZarrStoreMetadata metadata,
        (string? Variable, ZarrTileBounds Bounds, ParsedAxisFilters Filters, RasterRenderSpec RenderSpec) request)
        => ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Variable = request.Variable,
            Bounds = request.Bounds,
            Datetime = request.Filters.Datetime,
            VerticalIndex = request.Filters.VerticalIndex,
            MaxOutputBytes = MaxTileSliceBytes,
            TargetPixelWidth = ZarrTileRenderer.DefaultTileSize,
            TargetPixelHeight = ZarrTileRenderer.DefaultTileSize,
            CellMargin = ZarrTileSlicePlanner.CellMarginFor(request.RenderSpec.Resampling),
            AdmitsMarginRead = ResolveMarginReadBudget(context),
        });

    private static string? GetQueryValue(HttpContext context, string key)
    {
        if (!context.Request.Query.TryGetValue(key, out var values))
        {
            return null;
        }

        var value = values.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
