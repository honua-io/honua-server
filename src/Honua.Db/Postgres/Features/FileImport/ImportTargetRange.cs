// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Geometries;
using NetTopologySuite.Features;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

// Fits a feature's geometry to the coordinate range of the import target. A source with planar edges keeps its
// straight Cartesian coverage; other sources have edges that cross the antimeridian cut there.
internal sealed class ImportTargetRange
{
    private readonly int _targetSrid;
    private readonly Func<NtsGeometry, NtsGeometry> _fit;

    private ImportTargetRange(int targetSrid, Func<NtsGeometry, NtsGeometry> fit)
    {
        _targetSrid = targetSrid;
        _fit = fit;
    }

    public static ImportTargetRange For(IFeature feature, int targetSrid)
        => new(targetSrid, feature is IImportGeometrySource { HasPlanarEdges: true } ? WebMercatorRange.FitPlanar : WebMercatorRange.Fit);

    // The geometry itself when it already fits, otherwise the fitted geometry, which is empty when nothing of it fits.
    public NtsGeometry Fit(NtsGeometry geometry)
        => WebMercatorRange.Applies(geometry.SRID, _targetSrid) ? _fit(geometry) : geometry;
}
