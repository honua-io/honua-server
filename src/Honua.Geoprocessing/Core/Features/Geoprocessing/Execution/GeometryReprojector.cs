// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

internal sealed class GeometryReprojector(ICoordinateTransformService transforms)
{
    internal const int GeodeticSrid = 4326;

    private static readonly WellKnownCoordinateTransformService InMemoryTransforms = new();

    internal static GeometryReprojector InMemory { get; } = new(InMemoryTransforms);

    internal static GeometryReprojector From(IServiceProvider services)
        => new(services.GetService<ICoordinateTransformService>() ?? InMemoryTransforms);

    public async ValueTask<Geometry?> ReprojectAsync(Geometry geometry, int toSrid, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var reprojected = geometry.Copy();
        if (geometry.SRID != toSrid)
        {
            var ordinates = new OrdinateCollector();
            reprojected.Apply(ordinates);
            var xs = ordinates.Xs.ToArray();
            var ys = ordinates.Ys.ToArray();
            if (!await transforms.TransformPointsAsync(xs, ys, geometry.SRID, toSrid, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            reprojected.Apply(new OrdinateWriter(xs, ys));
        }

        reprojected.SRID = toSrid;
        return reprojected;
    }

    private sealed class OrdinateCollector : ICoordinateSequenceFilter
    {
        public List<double> Xs { get; } = [];

        public List<double> Ys { get; } = [];

        public bool Done => false;

        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            Xs.Add(seq.GetX(i));
            Ys.Add(seq.GetY(i));
        }
    }

    private sealed class OrdinateWriter(double[] xs, double[] ys) : ICoordinateSequenceFilter
    {
        private int _next;

        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            seq.SetX(i, xs[_next]);
            seq.SetY(i, ys[_next]);
            _next++;
        }
    }
}
