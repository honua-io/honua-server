// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    private const int WmsMaxFeatureInfoFeatures = 1000;
    private const int NearestFeatureCandidates = 100;
    private const double HalfPixel = 0.5;

    // The point asked about, in the request CRS, with the size of one map pixel.
    internal readonly record struct WmsClick((double X, double Y) Point, (double Width, double Height) Pixel)
    {
        private const double SmallestReach = 0.000001;

        public SkiaMapRenderer.RenderExtent Reach(double pixels)
        {
            var (reachX, reachY) = (Math.Max(Pixel.Width * pixels, SmallestReach), Math.Max(Pixel.Height * pixels, SmallestReach));
            return new(Point.X - reachX, Point.Y - reachY, Point.X + reachX, Point.Y + reachY);
        }

        public double PixelsTo(byte[]? wkb)
        {
            if (wkb is null || WkbReaderCache.Get().Read(wkb) is not { IsEmpty: false } geometry)
            {
                return double.MaxValue;
            }

            if (!double.IsFinite(Pixel.Width) || Pixel.Width <= 0 ||
                !double.IsFinite(Pixel.Height) || Pixel.Height <= 0)
            {
                return double.MaxValue;
            }

            var scaleX = 1 / Pixel.Width;
            var scaleY = 1 / Pixel.Height;
            if (!double.IsFinite(scaleX) || !double.IsFinite(scaleY))
            {
                return double.MaxValue;
            }

            var toPixels = new AffineTransformation().Translate(-Point.X, -Point.Y).Scale(scaleX, scaleY);
            var distance = toPixels.Transform(geometry).Distance(geometry.Factory.CreatePoint(new Coordinate(0, 0)));
            return double.IsFinite(distance) ? distance : double.MaxValue;
        }
    }

    private readonly record struct WmsFeatureInfoTarget
    {
        public required IFeatureReader Reader { get; init; }

        public required int StorageLayerId { get; init; }

        public required FeatureQuery Query { get; init; }

        public required int Limit { get; init; }

        public required WmsClick Click { get; init; }

        public required int RequestSrid { get; init; }
    }

    [RequiresPublishedLayerScope]
    private static async Task<(IReadOnlyList<Feature> Nearest, string? ExtentError)> QueryNearestFeaturesAsync(
        HttpContext context, WmsFeatureInfoTarget target, CancellationToken cancellationToken)
    {
        var candidateLimit = Math.Max(target.Limit, NearestFeatureCandidates);
        var (candidates, extentError) = await QueryWithinAsync(DefaultFeatureInfoTolerancePixels).ConfigureAwait(false);
        if (extentError is not null || candidates.Count <= 1)
        {
            return (candidates, extentError);
        }

        if (candidates.Count >= candidateLimit)
        {
            // The candidates may leave out the nearest feature, but one under the pixel itself is as near as any.
            var (underPixel, _) = await QueryWithinAsync(HalfPixel).ConfigureAwait(false);
            var underPixelIds = underPixel.Select(static feature => feature.Id).ToHashSet();
            candidates = [.. underPixel, .. candidates.Where(feature => !underPixelIds.Contains(feature.Id))];
        }

        return ([.. candidates.OrderBy(feature => target.Click.PixelsTo(feature.Geometry)).Take(target.Limit)], null);

        async Task<(IReadOnlyList<Feature> Features, string? ExtentError)> QueryWithinAsync(double pixels)
        {
            var storageSrid = target.Query.SpatialReferenceSrid ?? target.RequestSrid;
            var (searchExtent, error) = await TryTransformQueryExtentAsync(
                context, new(target.Click.Reach(pixels), target.RequestSrid, storageSrid), cancellationToken).ConfigureAwait(false);
            if (searchExtent is not { } extent)
            {
                return ([], error);
            }

            var query = target.Query with { SpatialFilter = CreateBboxSpatialFilter(extent, storageSrid), Limit = candidateLimit };
            var result = await target.Reader.QueryAsync(target.StorageLayerId, query, cancellationToken).ConfigureAwait(false);
            return (result.Items, null);
        }
    }
}
