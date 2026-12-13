// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

internal static class SceneGrpcMapping
{
    internal const string ThreeDimensionalTilesCapability = "3d-tiles";
    private const int Wgs84 = 4326;

    private const double MetersPerDegree = 111_320d;

    public static Proto.SceneMetadata ToSceneMetadata(SceneDatasetRecord record, string? baseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(record);

        var entry = SceneCatalog.ToEntry(record);
        var metadata = BuildBaseMetadata(entry, record.EditionGate, baseUrl);

        if (record.Extent is { } extent)
        {
            metadata.Extent = ToExtent3D(extent);
            metadata.InitialCamera = ToInitialCamera(extent);
        }

        return metadata;
    }

    public static Proto.SceneMetadata ToSceneMetadata(SceneDataset scene, string? baseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var entry = SceneCatalog.ToEntry(scene);
        return BuildBaseMetadata(entry, editionGate: null, baseUrl);
    }

    private static Proto.SceneMetadata BuildBaseMetadata(
        SceneCatalogEntry entry,
        string? editionGate,
        string? baseUrl)
    {
        var metadata = new Proto.SceneMetadata
        {
            SceneId = entry.Id,
            Title = entry.Name,
            Description = entry.Description ?? string.Empty,
            TilesetUrl = entry.ServingFormat == SceneServingFormat.ThreeDTiles
                ? BuildTilesetPath(entry.Id)
                : string.Empty,
            TerrainUrl = string.Empty,
            Edition = editionGate ?? string.Empty,
            ServingFormat = SceneGrpcResolutionMapper.ToProtoServingFormat(entry.ServingFormat),
            ContentKind = SceneGrpcResolutionMapper.ToProtoContentKind(entry.ContentKind),
            Auth = SceneGrpcResolutionMapper.ToProtoAuth(entry),
        };

        metadata.Capabilities.AddRange(SceneCatalog.CapabilitiesFor(entry.ServingFormat));

        if (SceneGrpcTargetResolver.NormalizeCredentialFreeHttpBaseUrl(baseUrl) is { } safeBaseUrl)
        {
            foreach (var link in SceneCatalog.BuildLinks(entry, safeBaseUrl))
            {
                metadata.Links.Add(SceneGrpcResolutionMapper.ToProtoLink(link));
            }
        }

        return metadata;
    }

    public static Proto.Extent3D ToExtent3D(SceneExtent extent)
    {
        ArgumentNullException.ThrowIfNull(extent);

        return new Proto.Extent3D
        {
            Extent = new Proto.Extent
            {
                Xmin = extent.XMin,
                Ymin = extent.YMin,
                Xmax = extent.XMax,
                Ymax = extent.YMax,
                SpatialReference = new Proto.SpatialReference { Wkid = Wgs84, LatestWkid = Wgs84 },
            },
            MinHeight = extent.ZMin ?? 0,
            MaxHeight = extent.ZMax ?? 0,
        };
    }

    public static Proto.Camera ToInitialCamera(SceneExtent extent)
    {
        ArgumentNullException.ThrowIfNull(extent);

        var centerLon = (extent.XMin + extent.XMax) / 2d;
        var centerLat = (extent.YMin + extent.YMax) / 2d;
        var spanDegrees = Math.Max(
            Math.Abs(extent.XMax - extent.XMin),
            Math.Abs(extent.YMax - extent.YMin));
        var height = Math.Max(1_000d, spanDegrees * MetersPerDegree * 1.5d);

        return new Proto.Camera
        {
            Longitude = centerLon,
            Latitude = centerLat,
            Height = height,
            Heading = 0,
            Pitch = -45,
            Roll = 0,
        };
    }

    public static string FormatMergeStrategy(RasterMergeStrategy strategy) => strategy switch
    {
        RasterMergeStrategy.Oldest => "oldest",
        RasterMergeStrategy.Average => "average",
        RasterMergeStrategy.Max => "max",
        RasterMergeStrategy.Min => "min",
        _ => "newest",
    };

    public static Proto.GetElevationResponse ToElevationResponse(
        ElevationPointResult result,
        RasterMergeStrategy mergeStrategy)
    {
        ArgumentNullException.ThrowIfNull(result);

        var response = new Proto.GetElevationResponse
        {
            NoData = result.NoData,
            OutOfBounds = result.OutOfBounds,
            X = result.X,
            Y = result.Y,
            MosaicRule = FormatMergeStrategy(mergeStrategy),
            Source = ToElevationSource(result.RasterIds, result.SourceSrid, result.PixelType, result.NoDataValue, result.VerticalUnit, result.VerticalDatum),
        };

        if (result is { Elevation: { } elevation, NoData: false, OutOfBounds: false })
        {
            response.Elevation = elevation;
        }

        return response;
    }

    public static Proto.GetElevationProfileResponse ToElevationProfileResponse(
        ElevationProfileResult result,
        RasterMergeStrategy mergeStrategy)
    {
        ArgumentNullException.ThrowIfNull(result);

        var response = new Proto.GetElevationProfileResponse
        {
            LineLengthMeters = result.LineLengthMeters,
            MosaicRule = FormatMergeStrategy(mergeStrategy),
            IsAllNoData = result.IsAllNoData,
            Source = ToElevationSource(result.RasterIds, result.SourceSrid, result.PixelType, result.NoDataValue, result.VerticalUnit, result.VerticalDatum),
        };

        foreach (var sample in result.Samples)
        {
            var profileSample = new Proto.ElevationProfileSample
            {
                DistanceMeters = sample.DistanceMeters,
                NoData = sample.NoData,
            };

            if (sample is { Elevation: { } elevation, NoData: false })
            {
                profileSample.Elevation = elevation;
            }

            response.Samples.Add(profileSample);
        }

        return response;
    }

    private static Proto.ElevationSource ToElevationSource(
        long[] rasterIds,
        int? sourceSrid,
        string? pixelType,
        double? noDataValue,
        string? verticalUnit,
        string? verticalDatum)
    {
        var source = new Proto.ElevationSource
        {
            PixelType = pixelType ?? string.Empty,
            VerticalUnit = verticalUnit ?? string.Empty,
            VerticalDatum = verticalDatum ?? string.Empty,
        };

        source.RasterIds.AddRange(rasterIds);

        if (sourceSrid is { } srid)
        {
            source.SourceSpatialReference = new Proto.SpatialReference { Wkid = srid, LatestWkid = srid };
        }

        if (noDataValue is { } noData)
        {
            source.NoDataValue = noData;
        }

        return source;
    }

    private static string BuildTilesetPath(string sceneId)
        => Honua.Scene.SceneUrls.TilesetRelativePath(sceneId);
}
