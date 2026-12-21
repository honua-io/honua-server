// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Protocols.Zarr.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Features.Protocols.Zarr;

internal sealed partial class ZarrTileService
{
    public async Task<IResult> HandleTilePlanAsync(
        HttpContext context,
        int layerId,
        string tileMatrixSetId,
        int z,
        int x,
        int y,
        CancellationToken cancellationToken)
    {
        var denied = await AuthorizeLayerIndexAsync(context, layerId, cancellationToken).ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        var requestDesc = BuildTilePlanRequest(context, layerId, new ZarrPlanTileTarget
        {
            TileMatrixSetId = tileMatrixSetId,
            Z = Math.Max(0, z),
            X = Math.Max(0, x),
            Y = Math.Max(0, y),
        });
        var registrations = await _store.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var storeResolution = ZarrTilePlanBuilder.SelectStore(registrations, GetQueryValue(context, "storeId"));

        if (x < 0 || y < 0 || z < 0)
        {
            return JsonPlan(ZarrTilePlanBuilder.BuildRefusal(requestDesc, storeResolution.Selection, "axis_out_of_range", "Tile coordinates must be non-negative."));
        }

        var (_, maxZoom) = ResolveSupportedZoomRange(context);
        if (!_tileMatrixSets.TryGetGeometry(tileMatrixSetId, maxZoom, out var geometry)
            || geometry.FindLevel(z) is not { } level
            || x >= level.MatrixWidth
            || y >= level.MatrixHeight
            || geometry.GetTileBounds(x, y, z) is not { } bounds)
        {
            return JsonPlan(ZarrTilePlanBuilder.BuildRefusal(requestDesc, storeResolution.Selection, "axis_out_of_range", "Requested tile matrix set or coordinates are out of range."));
        }

        if (!TryParseAxisFilters(context, out var datetime, out var verticalIndex, out var axisError))
        {
            return JsonPlan(ZarrTilePlanBuilder.BuildRefusal(requestDesc, storeResolution.Selection, "axis_out_of_range", axisError!));
        }

        var plan = ZarrTilePlanBuilder.BuildPlan(new ZarrPlanSliceInput(
            requestDesc,
            storeResolution,
            new ZarrTileBounds(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax),
            datetime,
            verticalIndex,
            geometry.Srid,
            MaxTileSliceBytes));
        return JsonPlan(plan);
    }

    public async Task<IResult> HandleWindowPlanAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken)
    {
        var denied = await AuthorizeLayerIndexAsync(context, layerId, cancellationToken).ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        var bboxRaw = GetQueryValue(context, "bbox");
        var crsRaw = GetQueryValue(context, "crs") ?? "EPSG:4326";
        var registrations = await _store.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var storeResolution = ZarrTilePlanBuilder.SelectStore(registrations, GetQueryValue(context, "storeId"));

        if (!TryParseBbox(bboxRaw, out var bbox) || !TryParseEpsg(crsRaw, out var srid))
        {
            var invalidReq = BuildWindowPlanRequest(context, layerId, new ZarrPlanWindowTarget { Bbox = [0, 0, 0, 0], Crs = crsRaw });
            return JsonPlan(ZarrTilePlanBuilder.BuildRefusal(invalidReq, storeResolution.Selection, "axis_out_of_range", "Valid 'bbox=minX,minY,maxX,maxY' and 'crs=EPSG:<code>' parameters are required."));
        }

        var requestDesc = BuildWindowPlanRequest(context, layerId, new ZarrPlanWindowTarget
        {
            Bbox = [bbox.MinX, bbox.MinY, bbox.MaxX, bbox.MaxY],
            Crs = crsRaw,
        });

        if (!TryParseAxisFilters(context, out var datetime, out var verticalIndex, out var axisError))
        {
            return JsonPlan(ZarrTilePlanBuilder.BuildRefusal(requestDesc, storeResolution.Selection, "axis_out_of_range", axisError!));
        }

        var plan = ZarrTilePlanBuilder.BuildPlan(new ZarrPlanSliceInput(
            requestDesc,
            storeResolution,
            bbox,
            datetime,
            verticalIndex,
            srid,
            ZarrTilePlanConstants.MaxDecodedBytes));
        return JsonPlan(plan);
    }

    private static IResult JsonPlan(ZarrTilePlanResponse plan)
        => Results.Json(plan, ZarrJsonContext.Default.ZarrTilePlanResponse);

    private static ZarrPlanRequestDescriptor BuildTilePlanRequest(HttpContext context, int layerId, ZarrPlanTileTarget tile)
        => new()
        {
            LayerId = layerId.ToString(CultureInfo.InvariantCulture),
            RequestKind = "tile",
            Tile = tile,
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

    private static bool TryParseAxisFilters(
        HttpContext context,
        out (DateTimeOffset? Start, DateTimeOffset? End)? datetime,
        out int? verticalIndex,
        out string? error)
    {
        datetime = null;
        verticalIndex = null;
        error = null;

        var datetimeRaw = GetQueryValue(context, "datetime");
        if (!string.IsNullOrWhiteSpace(datetimeRaw))
        {
            if (!Iso8601TemporalIntervalParser.TryParseRange(datetimeRaw, out var start, out var end, out var dtError))
            {
                error = dtError ?? "Invalid datetime parameter.";
                return false;
            }

            datetime = (start, end);
        }

        var elevationRaw = GetQueryValue(context, "elevation");
        if (!string.IsNullOrWhiteSpace(elevationRaw))
        {
            if (!int.TryParse(elevationRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                error = "The elevation parameter must be a non-negative grid index.";
                return false;
            }

            verticalIndex = parsed;
        }

        return true;
    }

    private static bool TryParseBbox(string? raw, out ZarrTileBounds bounds)
    {
        bounds = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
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
            return false;
        }

        bounds = new ZarrTileBounds(minX, minY, maxX, maxY);
        return true;
    }

    private static bool TryParseEpsg(string raw, out int srid)
    {
        srid = 0;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[5..];
        }

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out srid) && srid > 0;
    }
}
