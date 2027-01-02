// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Protocols.Zarr.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Features.Protocols.Zarr;

internal sealed partial class ZarrTileService
{
    private readonly record struct ParsedAxisFilters
    {
        public (DateTimeOffset? Start, DateTimeOffset? End)? Datetime { get; init; }
        public int? VerticalIndex { get; init; }
        public string? Error { get; init; }
    }

    public async Task<IResult> HandleTilePlanAsync(
        HttpContext context,
        ZarrTileRouteTarget target,
        CancellationToken cancellationToken)
    {
        var denied = await AuthorizeStorageLayerAsync(context, target.LayerId, cancellationToken).ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        var requestDesc = BuildTilePlanRequest(context, target);
        var registrations = await _store.ListByLayerAsync(target.LayerId, cancellationToken).ConfigureAwait(false);
        var storeResolution = ZarrTilePlanBuilder.SelectStore(registrations, GetQueryValue(context, "storeId"));
        return JsonPlan(BuildTilePlanResult(context, target, (requestDesc, storeResolution)));
    }

    private ZarrTilePlanResponse BuildTilePlanResult(
        HttpContext context,
        ZarrTileRouteTarget target,
        (ZarrPlanRequestDescriptor Request, ZarrStoreResolution Store) planInput)
    {
        if (target.X < 0 || target.Y < 0 || target.Z < 0)
        {
            return AxisRefusal(planInput.Request, planInput.Store.Selection, "Tile coordinates must be non-negative.");
        }

        var (_, maxZoom) = ResolveSupportedZoomRange(context);
        if (!_tileMatrixSets.TryGetGeometry(target.TileMatrixSetId, maxZoom, out var geometry)
            || geometry.FindLevel(target.Z) is not { } level
            || target.X >= level.MatrixWidth
            || target.Y >= level.MatrixHeight
            || geometry.GetTileBounds(target.X, target.Y, target.Z) is not { } bounds)
        {
            return AxisRefusal(planInput.Request, planInput.Store.Selection, "Requested tile matrix set or coordinates are out of range.");
        }

        var filters = ParseAxisFilters(context);
        if (filters.Error is not null)
        {
            return AxisRefusal(planInput.Request, planInput.Store.Selection, filters.Error);
        }

        var sliceInput = new ZarrPlanSliceInput
        {
            Request = planInput.Request,
            StoreResolution = planInput.Store,
            Bounds = new ZarrTileBounds(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax),
            Datetime = filters.Datetime,
            VerticalIndex = filters.VerticalIndex,
            RequestedSrid = geometry.Srid,
            MaxOutputBytes = MaxTileSliceBytes,
            SubsetLimits = TileSubsetLimits,
        };
        return BuildPlannedTileWithRenderSpec(context, planInput, sliceInput);
    }

    private static ZarrTilePlanResponse BuildPlannedTileWithRenderSpec(
        HttpContext context,
        (ZarrPlanRequestDescriptor Request, ZarrStoreResolution Store) planInput,
        ZarrPlanSliceInput sliceInput)
    {
        var boundRender = BindRenderParameters(context.Request.Query);
        if (boundRender.Error is { } renderError)
        {
            return RenderRefusal(planInput.Request, planInput.Store.Selection, renderError);
        }

        var renderSpec = boundRender.Spec!;
        var requestWithRender = renderSpec.IsDefault
            ? planInput.Request
            : planInput.Request with { RenderSpecHash = renderSpec.CanonicalHash };

        var plan = ZarrTilePlanBuilder.BuildPlan(sliceInput with
        {
            Request = requestWithRender,
            CellMargin = ZarrTileSlicePlanner.CellMarginFor(renderSpec.Resampling),
            AdmitsMarginRead = ResolveMarginReadBudget(context),
        });
        if (plan.Decision.Outcome == "allow"
            && plan.Reads.Length > 0
            && ValidateSliceRenderSpec(renderSpec, plan.Reads[0].Dtype) is { } ruleError)
        {
            return RenderRefusal(requestWithRender, planInput.Store.Selection, ruleError);
        }

        return plan;
    }

    public async Task<IResult> HandleWindowPlanAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken)
    {
        var denied = await AuthorizeStorageLayerAsync(context, layerId, cancellationToken).ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        var registrations = await _store.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var storeResolution = ZarrTilePlanBuilder.SelectStore(registrations, GetQueryValue(context, "storeId"));
        return JsonPlan(BuildWindowPlanResult(context, layerId, storeResolution));
    }

    private static ZarrTilePlanResponse BuildWindowPlanResult(
        HttpContext context,
        int layerId,
        ZarrStoreResolution storeResolution)
    {
        var crsRaw = GetQueryValue(context, "crs") ?? "EPSG:4326";
        var bbox = ParseBbox(GetQueryValue(context, "bbox"));
        var srid = ParseEpsg(crsRaw);
        if (bbox is null || srid is null)
        {
            var invalidReq = BuildWindowPlanRequest(context, layerId, new ZarrPlanWindowTarget { Bbox = [0, 0, 0, 0], Crs = crsRaw });
            return AxisRefusal(invalidReq, storeResolution.Selection, "Valid 'bbox=minX,minY,maxX,maxY' and 'crs=EPSG:<code>' parameters are required.");
        }

        var requestDesc = BuildWindowPlanRequest(context, layerId, new ZarrPlanWindowTarget
        {
            Bbox = [bbox.Value.MinX, bbox.Value.MinY, bbox.Value.MaxX, bbox.Value.MaxY],
            Crs = crsRaw,
        });
        var filters = ParseAxisFilters(context);
        if (filters.Error is not null)
        {
            return AxisRefusal(requestDesc, storeResolution.Selection, filters.Error);
        }

        return ZarrTilePlanBuilder.BuildPlan(new ZarrPlanSliceInput
        {
            Request = requestDesc,
            StoreResolution = storeResolution,
            Bounds = bbox.Value,
            Datetime = filters.Datetime,
            VerticalIndex = filters.VerticalIndex,
            RequestedSrid = srid.Value,
            MaxOutputBytes = ZarrTilePlanConstants.MaxDecodedBytes,
            SubsetLimits = new ZarrSubsetReadLimits(MaxOutputBytes: ZarrTilePlanConstants.MaxDecodedBytes),
        });
    }

    private static ZarrTilePlanResponse AxisRefusal(
        ZarrPlanRequestDescriptor request,
        ZarrPlanStoreSelection selection,
        string message)
        => ZarrTilePlanBuilder.BuildRefusal(new ZarrPlanRefusalInput
        {
            Request = request,
            StoreSelection = selection,
            Code = "axis_out_of_range",
            Message = message,
        });

    private static ZarrTilePlanResponse RenderRefusal(
        ZarrPlanRequestDescriptor request,
        ZarrPlanStoreSelection selection,
        RasterRenderError error)
        => ZarrTilePlanBuilder.BuildRefusal(new ZarrPlanRefusalInput
        {
            Request = request,
            StoreSelection = selection,
            Code = error.Code,
            Message = error.Message,
        });

    private static IResult JsonPlan(ZarrTilePlanResponse plan)
        => Results.Json(plan, ZarrJsonContext.Default.ZarrTilePlanResponse);

    private static ZarrPlanRequestDescriptor BuildTilePlanRequest(HttpContext context, ZarrTileRouteTarget target)
        => new()
        {
            LayerId = target.LayerId.ToString(CultureInfo.InvariantCulture),
            RequestKind = "tile",
            Tile = new ZarrPlanTileTarget
            {
                TileMatrixSetId = target.TileMatrixSetId,
                Z = Math.Max(0, target.Z),
                X = Math.Max(0, target.X),
                Y = Math.Max(0, target.Y),
            },
            Variable = GetQueryValue(context, "variable"),
            Datetime = GetQueryValue(context, "datetime"),
            Elevation = GetQueryValue(context, "elevation"),
        };

    private static ZarrPlanRequestDescriptor BuildWindowPlanRequest(HttpContext context, int layerId, ZarrPlanWindowTarget window)
        => new()
        {
            LayerId = layerId.ToString(CultureInfo.InvariantCulture),
            RequestKind = "window",
            Window = window,
            Variable = GetQueryValue(context, "variable"),
            Datetime = GetQueryValue(context, "datetime"),
            Elevation = GetQueryValue(context, "elevation"),
        };

    private static ParsedAxisFilters ParseAxisFilters(HttpContext context)
    {
        (DateTimeOffset? Start, DateTimeOffset? End)? datetime = null;
        var datetimeRaw = GetQueryValue(context, "datetime");
        if (!string.IsNullOrWhiteSpace(datetimeRaw))
        {
            if (!Iso8601TemporalIntervalParser.TryParseRange(datetimeRaw, out var start, out var end, out var dtError))
            {
                return new ParsedAxisFilters { Error = dtError ?? "Invalid datetime parameter." };
            }

            datetime = (start, end);
        }

        var elevationRaw = GetQueryValue(context, "elevation");
        if (!string.IsNullOrWhiteSpace(elevationRaw))
        {
            if (!int.TryParse(elevationRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                return new ParsedAxisFilters { Error = "The elevation parameter must be a non-negative grid index." };
            }

            return new ParsedAxisFilters { Datetime = datetime, VerticalIndex = parsed };
        }

        return new ParsedAxisFilters { Datetime = datetime };
    }

    private static ZarrTileBounds? ParseBbox(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var minX)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var minY)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxX)
            || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxY)
            || !double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY)
            || maxX <= minX || maxY <= minY)
        {
            return null;
        }

        return new ZarrTileBounds(minX, minY, maxX, maxY);
    }

    private static int? ParseEpsg(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[5..];
        }

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var srid) && srid > 0
            ? srid
            : null;
    }
}
