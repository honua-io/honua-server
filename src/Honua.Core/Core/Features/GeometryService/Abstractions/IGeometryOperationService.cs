// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Crs;

namespace Honua.Core.Features.GeometryService.Abstractions;

public sealed record BufferPlane(byte[] Wkb, double MetersPerUnit);

public interface IGeometryOperationService
{
    Task<byte[]> BufferAsync(byte[] wkb, int srid, double distance, bool geodesic, CancellationToken ct = default);

    // The input in the plane where BufferAsync draws its offset curves, so that a caller can
    // measure those curves before asking for them.
    Task<BufferPlane> ProjectToBufferPlaneAsync(byte[] wkb, int srid, CancellationToken ct = default)
        => throw new NotSupportedException();

    Task<byte[]> SimplifyAsync(byte[] wkb, double tolerance, bool preserveTopology, CancellationToken ct = default);

    Task<byte[]> ProjectAsync(byte[] wkb, int fromSrid, int toSrid, CancellationToken ct = default);

    Task<byte[]> ProjectAsync(
        byte[] wkb,
        int fromSrid,
        int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken ct = default)
        => ProjectAsync(wkb, fromSrid, toSrid, ct);

    // The Many methods return one result per input, in input order, and fail as a whole when any input fails.
    async Task<IReadOnlyList<byte[]>> ProjectManyAsync(
        IReadOnlyList<byte[]> wkbs,
        int fromSrid,
        int toSrid,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wkbs);
        var projected = new byte[wkbs.Count][];
        for (var i = 0; i < projected.Length; i++)
        {
            projected[i] = await ProjectAsync(wkbs[i], fromSrid, toSrid, ct).ConfigureAwait(false);
        }

        return projected;
    }

    Task<byte[]> MakeValidAsync(byte[] wkb, int srid, CancellationToken ct = default);

    Task<byte[]> UnionAsync(byte[][] wkbs, int srid, CancellationToken ct = default);

    Task<byte[]> IntersectAsync(byte[] targetWkb, byte[] intersectorWkb, int srid, CancellationToken ct = default);

    Task<byte[]> ClipAsync(byte[] targetWkb, byte[] clipEnvelopeWkb, int srid, CancellationToken ct = default);

    Task<byte[]> DifferenceAsync(byte[] targetWkb, byte[] eraserWkb, int srid, CancellationToken ct = default);

    Task<double> AreaAsync(byte[] wkb, int srid, CancellationToken ct = default);

    async Task<IReadOnlyList<double>> AreaManyAsync(IReadOnlyList<byte[]> wkbs, int srid, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wkbs);
        var areas = new double[wkbs.Count];
        for (var i = 0; i < areas.Length; i++)
        {
            areas[i] = await AreaAsync(wkbs[i], srid, ct).ConfigureAwait(false);
        }

        return areas;
    }

    Task<double> LengthAsync(byte[] wkb, int srid, CancellationToken ct = default);

    async Task<IReadOnlyList<double>> LengthManyAsync(IReadOnlyList<byte[]> wkbs, int srid, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wkbs);
        var lengths = new double[wkbs.Count];
        for (var i = 0; i < lengths.Length; i++)
        {
            lengths[i] = await LengthAsync(wkbs[i], srid, ct).ConfigureAwait(false);
        }

        return lengths;
    }

    Task<double> DistanceAsync(byte[] wkbA, byte[] wkbB, int srid, CancellationToken ct = default)
        => throw new NotSupportedException();

    Task<byte[]> SegmentizeGeodesicAsync(byte[] wkb, int srid, double maxSegmentLengthMeters, CancellationToken ct = default)
        => throw new NotSupportedException();
}
