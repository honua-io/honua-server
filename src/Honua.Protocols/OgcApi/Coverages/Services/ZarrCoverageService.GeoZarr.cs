// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.GeoZarr;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Protocols.Ogc.Api.Coverages.Models;

namespace Honua.Protocols.Ogc.Api.Coverages.Services;

internal sealed partial class ZarrCoverageService
{
    private static ZarrTileSlicePlanResult PlanGeoTiffSlice(
        ZarrStoreMetadata metadata,
        ZarrGeoTiffCoverageRequest request,
        RasterExtent window)
        => ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Variable = request.Variable,
            Bounds = new ZarrTileBounds(window.XMin, window.YMin, window.XMax, window.YMax),
            Datetime = request.DateTime,
            VerticalIndex = request.SliceIndex,
            MaxOutputBytes = MaxGeoTiffReadBytes,
            TargetPixelWidth = request.ScaleSize?.Width,
            TargetPixelHeight = request.ScaleSize?.Height,
        });

    private static GeoZarrCoverageDescriptor? CreateGeoZarrDescriptor(ZarrStoreMetadata metadata)
    {
        if (GeoZarrDiscoveryProjection.Project(metadata) is not { } discovery)
        {
            return null;
        }

        return new GeoZarrCoverageDescriptor
        {
            ProjCode = discovery.ProjCode,
            ProjEpsg = discovery.ProjEpsg,
            ProjWkt2 = discovery.ProjWkt2,
            ProjTransform = discovery.ProjTransform is null ? null : [.. discovery.ProjTransform],
            ProjBbox = [.. discovery.ProjBbox],
            SpatialDimensions = [.. discovery.SpatialDimensions],
            Registration = discovery.Registration,
            AssetRoles = [.. discovery.AssetRoles],
            ResolutionLevels = discovery.ResolutionLevels.Select(MapLevel).ToImmutableArray(),
            TileMatrixSet = discovery.TileMatrixSet is null ? null : MapTileMatrixSet(discovery.TileMatrixSet),
        };
    }

    private static GeoZarrCoverageLevelDescriptor MapLevel(GeoZarrResolutionLevelDescriptor level)
        => new()
        {
            AssetPath = level.AssetPath,
            Shape = level.Shape is null ? null : [.. level.Shape],
            ResolutionX = level.ResolutionX,
            ResolutionY = level.ResolutionY,
            ResamplingMethod = level.ResamplingMethod,
            DerivedFrom = level.DerivedFrom,
        };

    private static GeoZarrCoverageTileMatrixSet MapTileMatrixSet(GeoZarrTileMatrixSetDescriptor tms)
        => new()
        {
            Id = tms.Id,
            Title = tms.Title,
            Crs = tms.Crs,
            OrderedAxes = [.. tms.OrderedAxes],
            TileMatrices = tms.TileMatrices.Select(MapTileMatrix).ToImmutableArray(),
        };

    private static GeoZarrCoverageTileMatrix MapTileMatrix(GeoZarrTileMatrixDescriptor matrix)
        => new()
        {
            Id = matrix.Id,
            AssetPath = matrix.AssetPath,
            ScaleDenominator = matrix.ScaleDenominator,
            CellSize = matrix.CellSize,
            PointOfOrigin = [.. matrix.PointOfOrigin],
            TileWidth = matrix.TileWidth,
            TileHeight = matrix.TileHeight,
            MatrixWidth = matrix.MatrixWidth,
            MatrixHeight = matrix.MatrixHeight,
        };
}
