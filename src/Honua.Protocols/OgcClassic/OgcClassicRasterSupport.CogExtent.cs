// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Classic;

internal static partial class OgcClassicRasterSupport
{
    private static async Task<ResolvedExtent?> TryResolveCogExtentCoreAsync(
        HttpContext context,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var cogStore = context.RequestServices.GetService<ICogStore>();
        if (cogStore is null)
        {
            return null;
        }

        var scanned = (await cogStore.ListByLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false))
            .Where(static reg => reg.Metadata is { Width: > 0, Height: > 0 })
            .ToArray();
        if (scanned.Length == 0)
        {
            return null;
        }

        var firstSrid = ResolveNormalizedCogSrid(scanned[0].Metadata!);
        if (scanned.All(reg => ResolveNormalizedCogSrid(reg.Metadata!) == firstSrid))
        {
            return BuildNativeCogExtent(scanned, firstSrid);
        }

        var mixed = await TryResolveMixedProjectionCogExtentAsync(context, scanned, cancellationToken)
            .ConfigureAwait(false);
        return mixed ?? BuildMatchingSridCogExtent(scanned, firstSrid);
    }

    private sealed class Crs84Accumulator
    {
        private bool _hasBox;
        private bool _crossesAntimeridian;
        private double _west = double.MaxValue;
        private double _south = double.MaxValue;
        private double _east = double.MinValue;
        private double _north = double.MinValue;

        public void Add((double MinLon, double MinLat, double MaxLon, double MaxLat) box)
        {
            _hasBox = true;
            if (box.MinLon > box.MaxLon)
            {
                _crossesAntimeridian = true;
            }
            else
            {
                _west = Math.Min(_west, box.MinLon);
                _east = Math.Max(_east, box.MaxLon);
            }

            _south = Math.Min(_south, box.MinLat);
            _north = Math.Max(_north, box.MaxLat);
        }

        public ResolvedExtent? Build()
            => _hasBox
                ? new ResolvedExtent
                {
                    West = _crossesAntimeridian ? -180d : _west,
                    South = _south,
                    East = _crossesAntimeridian ? 180d : _east,
                    North = _north,
                    Srid = 4326,
                }
                : null;
    }

    private static async Task<ResolvedExtent?> TryResolveMixedProjectionCogExtentAsync(
        HttpContext context,
        CogRegistration[] scanned,
        CancellationToken cancellationToken)
    {
        var services = (
            context.RequestServices.GetService<ICoordinateTransformService>(),
            context.RequestServices.GetService<ICogFootprintTransformer>());
        var accumulator = new Crs84Accumulator();
        foreach (var reg in scanned)
        {
            var box = await TryTransformCogExtentToCrs84Async(reg.Metadata!, services, cancellationToken)
                .ConfigureAwait(false);
            if (box is { } wgs)
            {
                accumulator.Add(wgs);
            }
        }

        return accumulator.Build();
    }

    private static async Task<(double MinLon, double MinLat, double MaxLon, double MaxLat)?> TryTransformCogExtentToCrs84Async(
        CogMetadata metadata,
        (ICoordinateTransformService? Transform, ICogFootprintTransformer? Footprint) services,
        CancellationToken cancellationToken)
    {
        var srid = ResolveNormalizedCogSrid(metadata);
        var extent = metadata.Extent;
        var transformed = await OgcExtentTransformer
            .TryTransformExtentToCrs84Async(
                extent.XMin, extent.YMin, extent.XMax, extent.YMax, srid, services.Transform, cancellationToken)
            .ConfigureAwait(false);
        if (transformed is not null)
        {
            return transformed;
        }

        if (services.Footprint is null)
        {
            return null;
        }

        var footprint = await services.Footprint
            .TransformFootprintAsync(extent with { Srid = srid }, 4326, cancellationToken)
            .ConfigureAwait(false);
        return footprint is { } box && IsFiniteBox(box)
            ? (box.XMin, box.YMin, box.XMax, box.YMax)
            : null;
    }

    private static int ResolveNormalizedCogSrid(CogMetadata metadata)
    {
        var raw = metadata.Extent.Srid is > 0 ? metadata.Extent.Srid.Value : metadata.Srid;
        if (raw <= 0)
        {
            return 3857;
        }

        return SpatialReferenceExtensions.IsWebMercatorSrid(raw) ? 3857 : raw;
    }

    private static ResolvedExtent BuildNativeCogExtent(CogRegistration[] scanned, int srid) => new()
    {
        West = scanned.Min(static reg => reg.Metadata!.Extent.XMin),
        South = scanned.Min(static reg => reg.Metadata!.Extent.YMin),
        East = scanned.Max(static reg => reg.Metadata!.Extent.XMax),
        North = scanned.Max(static reg => reg.Metadata!.Extent.YMax),
        Srid = srid,
    };

    private static ResolvedExtent BuildMatchingSridCogExtent(CogRegistration[] scanned, int srid)
    {
        var matching = scanned.Where(reg => ResolveNormalizedCogSrid(reg.Metadata!) == srid).ToArray();
        return BuildNativeCogExtent(matching, srid);
    }

    private static bool IsFiniteBox(RasterExtent box)
        => double.IsFinite(box.XMin)
            && double.IsFinite(box.YMin)
            && double.IsFinite(box.XMax)
            && double.IsFinite(box.YMax)
            && box.XMax > box.XMin
            && box.YMax > box.YMin;
}
