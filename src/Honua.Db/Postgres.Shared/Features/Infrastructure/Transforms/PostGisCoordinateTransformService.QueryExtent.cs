// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Data.Common;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Infrastructure.Transforms;

internal sealed partial class PostGisCoordinateTransformService
{
    // PROJ refuses points far from a projection's area of use (for transverse Mercator, those near the equator a
    // quarter turn away). Data often reaches past the published area of use, but not this far past it.
    internal const double AreaOfUseMarginDegrees = 60;

    // The straight edges of a wider box curve by more than a pixel between the few points TransformExtentAsync samples.
    private const double CoarselySampledSpanDegrees = 5;
    private const int MinRingSegmentsPerEdge = 64;
    private const int MaxRingSegmentsPerEdge = 1024;
    private const double MaxProjectedStepMeters = 10_000;
    private const double MaxGeographicStepDegrees = 0.5;

    private static readonly ConcurrentDictionary<int, GeographicWindow> AreasOfUse = new();

    public async ValueTask<QueryExtentTransform> TransformQueryExtentAsync(
        QueryExtentRequest request, CancellationToken cancellationToken = default)
    {
        var ((minX, minY, maxX, maxY), fromSrid, toSrid) = request;
        if (IsIdentityTransform(fromSrid, toSrid)
            || TryTransformExtentInMemory(minX, minY, maxX, maxY, fromSrid, toSrid, out _)
            || await GetStorageWindowAsync(toSrid, cancellationToken).ConfigureAwait(false) is not { } storage)
        {
            return await TransformWholeAsync().ConfigureAwait(false);
        }

        if (await ResolveRequestWindowAsync(request.Box, fromSrid, cancellationToken).ConfigureAwait(false) is not { } requested)
        {
            return QueryExtentTransform.Unknown;
        }

        return !requested.PastWorld && requested.Window.Span <= CoarselySampledSpanDegrees && storage.Contains(requested.Window)
            ? await TransformWholeAsync().ConfigureAwait(false)
            : await TransformClippedAsync(storage.Intersect(requested.Window), toSrid, cancellationToken).ConfigureAwait(false);

        async ValueTask<QueryExtentTransform> TransformWholeAsync()
            => await TransformExtentAsync(minX, minY, maxX, maxY, fromSrid, toSrid, cancellationToken).ConfigureAwait(false) is { } box
                ? QueryExtentTransform.Within(box)
                : QueryExtentTransform.Unknown;
    }

    // Null when the CRS does not say where it applies.
    private async ValueTask<GeographicWindow?> GetStorageWindowAsync(int srid, CancellationToken cancellationToken)
        => GeographicSridClassifier.IsGeographicSrid(srid) || IsWebMercatorSrid(srid)
            ? GeographicWindow.World
            : (await GetAreaOfUseAsync(srid, cancellationToken).ConfigureAwait(false))?.Widen(AreaOfUseMarginDegrees);

    private async Task<QueryExtentTransform> TransformClippedAsync(
        IEnumerable<GeographicWindow> parts, int toSrid, CancellationToken cancellationToken)
    {
        (double MinX, double MinY, double MaxX, double MaxY)? union = null;
        foreach (var part in parts)
        {
            var (xs, ys) = RingAround((part.West, part.South, part.East, part.North), MaxGeographicStepDegrees);
            if (!await TransformPointsAsync(xs, ys, SpatialConstants.DefaultSrid, toSrid, cancellationToken).ConfigureAwait(false))
            {
                return QueryExtentTransform.Unknown;
            }

            var box = (MinX: xs.Min(), MinY: ys.Min(), MaxX: xs.Max(), MaxY: ys.Max());
            union = union is { } known
                ? (Math.Min(known.MinX, box.MinX), Math.Min(known.MinY, box.MinY), Math.Max(known.MaxX, box.MaxX), Math.Max(known.MaxY, box.MaxY))
                : box;
        }

        return union is { } found ? QueryExtentTransform.Within(found) : QueryExtentTransform.Outside;
    }

    // Null when the request CRS itself is unknown.
    private async Task<(GeographicWindow Window, bool PastWorld)?> ResolveRequestWindowAsync(
        (double MinX, double MinY, double MaxX, double MaxY) box, int fromSrid, CancellationToken cancellationToken)
    {
        if (GeographicSridClassifier.IsGeographicSrid(fromSrid))
        {
            return WithinWorld(new((box.MinX, box.MaxX), (box.MinY, box.MaxY)));
        }

        if (IsWebMercatorSrid(fromSrid))
        {
            var (west, south) = WebMercatorToLonLat(box.MinX, box.MinY);
            var (east, north) = WebMercatorToLonLat(box.MaxX, box.MaxY);
            return WithinWorld(new((west, east), (south, north)));
        }

        var (xs, ys) = RingAround(box, MaxProjectedStepMeters);
        if (await TransformPointsAsync(xs, ys, fromSrid, SpatialConstants.DefaultSrid, cancellationToken).ConfigureAwait(false))
        {
            return (GeographicWindow.AroundRing(xs, ys), false);
        }

        // The box reaches past the domain of its own CRS, so it can hold any place on earth.
        var centre = await TransformPointAsync(
            (box.MinX + box.MaxX) / 2, (box.MinY + box.MaxY) / 2, fromSrid, SpatialConstants.DefaultSrid, cancellationToken).ConfigureAwait(false);
        return centre is null ? null : (GeographicWindow.World, true);
    }

    private static (GeographicWindow Window, bool PastWorld) WithinWorld(GeographicWindow window)
    {
        var world = GeographicWindow.World;
        var clamped = new GeographicWindow(
            (Math.Clamp(window.West, world.West, world.East), Math.Clamp(window.East, world.West, world.East)),
            (Math.Clamp(window.South, world.South, world.North), Math.Clamp(window.North, world.South, world.North)));
        var turned = window.West > window.East ? clamped with { Longitudes = (clamped.West, clamped.East + 360) } : clamped;
        return (turned, clamped != window);
    }

    internal static int ComputeRingSegmentsPerEdge((double MinX, double MinY, double MaxX, double MaxY) box, double maxStepSize)
    {
        var maxSpan = Math.Max(box.MaxX - box.MinX, box.MaxY - box.MinY);
        if (!double.IsFinite(maxSpan) || maxSpan <= 0)
        {
            return MinRingSegmentsPerEdge;
        }

        return (int)Math.Clamp(Math.Ceiling(maxSpan / maxStepSize), MinRingSegmentsPerEdge, MaxRingSegmentsPerEdge);
    }

    internal static (double[] Xs, double[] Ys) RingAround((double MinX, double MinY, double MaxX, double MaxY) box, double maxStepSize)
    {
        var segments = ComputeRingSegmentsPerEdge(box, maxStepSize);
        var (xs, ys) = (new double[4 * segments], new double[4 * segments]);
        for (var step = 0; step < segments; step++)
        {
            var (alongX, alongY) = ((box.MaxX - box.MinX) * step / segments, (box.MaxY - box.MinY) * step / segments);
            (xs[step], ys[step]) = (box.MinX + alongX, box.MinY);
            (xs[segments + step], ys[segments + step]) = (box.MaxX, box.MinY + alongY);
            (xs[(2 * segments) + step], ys[(2 * segments) + step]) = (box.MaxX - alongX, box.MaxY);
            (xs[(3 * segments) + step], ys[(3 * segments) + step]) = (box.MinX, box.MaxY - alongY);
        }

        return (xs, ys);
    }

    // Null when the CRS has no recorded area of use, or PostGIS is older than 3.4 and cannot report it.
    private async Task<GeographicWindow?> GetAreaOfUseAsync(int srid, CancellationToken cancellationToken)
    {
        if (AreasOfUse.TryGetValue(srid, out var cached))
        {
            return cached;
        }

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT ST_X(p.point_sw), ST_Y(p.point_sw), ST_X(p.point_ne), ST_Y(p.point_ne)
                FROM spatial_ref_sys r
                CROSS JOIN LATERAL postgis_srs(r.auth_name::text, r.auth_srid::text) p
                WHERE r.srid = @srid AND r.auth_name IS NOT NULL AND p.point_sw IS NOT NULL AND p.point_ne IS NOT NULL
                LIMIT 1
                """;
            AddParameter(command, "@srid", srid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? AreasOfUse.GetOrAdd(srid, new GeographicWindow((reader.GetDouble(0), reader.GetDouble(2)), (reader.GetDouble(1), reader.GetDouble(3))))
                : null;
        }
        catch (DbException exception)
        {
            Log.AreaOfUseUnavailable(_logger, srid, exception);
            return null;
        }
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 7395,
            Level = LogLevel.Debug,
            Message = "PostGIS reports no area of use for SRID {Srid}")]
        public static partial void AreaOfUseUnavailable(ILogger logger, int srid, Exception exception);
    }
}
