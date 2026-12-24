// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

// A class rather than a struct: on the Native AOT image a struct returned through this async resolution chain arrives corrupted.
internal sealed class CrsUnits
{
    private CrsUnits()
    {
        IsGeographic = true;
        MetersPerUnit = double.NaN;
    }

    private CrsUnits(double metersPerUnit)
    {
        MetersPerUnit = metersPerUnit;
    }

    public static CrsUnits Geographic { get; } = new();

    public static CrsUnits WebMercator { get; } = new(1.0) { IsWebMercator = true };

    public bool IsGeographic { get; }

    // Web Mercator metres stretch by sec(latitude) on the ground, so its distances and areas are always measured on the ellipsoid.
    public bool IsWebMercator { get; private init; }

    public double MetersPerUnit { get; }

    public static CrsUnits Projected(double metersPerUnit) => new(metersPerUnit);
}

internal sealed class GeometryMeasure
{
    public static readonly GeometryMeasure Area = new()
    {
        Geodesic = GeodesicGeometryOperations.ComputeGeodesicAreaSquareMeters,
        Planar = static geometry => geometry.Area,
        UnitExponent = 2,
        CrsUnitLabel = "input-crs-units-squared",
    };

    public static readonly GeometryMeasure Length = new()
    {
        Geodesic = GeodesicGeometryOperations.ComputeGeodesicLengthMeters,
        Planar = static geometry => geometry.Length,
        UnitExponent = 1,
        CrsUnitLabel = "input-crs-units",
    };

    public required Func<Geometry, double> Geodesic { get; init; }

    public required Func<Geometry, double> Planar { get; init; }

    public required int UnitExponent { get; init; }

    public required string CrsUnitLabel { get; init; }
}

internal readonly record struct MeasureRequest
{
    public required Geometry Geometry { get; init; }

    public required MeasuredGeometryInputs Inputs { get; init; }

    public required GeometryMeasure Measure { get; init; }
}

internal sealed record MeasureOutcome(double Value, string Unit, string? Error)
{
    public static MeasureOutcome Unprojectable(int srid)
        => new(double.NaN, string.Empty, $"SRID {srid} cannot be transformed to geographic coordinates for a geodesic calculation");
}

// Geodesic work runs on WGS 84 longitude/latitude whatever the input CRS; planar work reports the CRS's own linear unit converted to the requested unit, except on Web Mercator, which always measures geodesically.
internal sealed class CrsMeasurementFrame(IServiceScopeFactory? scopes = null)
{
    public async ValueTask<CrsUnits> ResolveUnitsAsync(int srid, CancellationToken cancellationToken)
    {
        if (scopes is null)
        {
            return StaticUnits(srid);
        }

        await using var scope = scopes.CreateAsyncScope();
        return await ResolveUnitsAsync(scope.ServiceProvider, srid, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<CrsUnits> ResolveUnitsAsync(
        IServiceProvider services,
        int srid,
        CancellationToken cancellationToken)
    {
        if (SpatialReferenceExtensions.IsWebMercatorSrid(srid))
        {
            return CrsUnits.WebMercator;
        }

        var classifier = services.GetService<IGeographicSridClassifier>();
        if (classifier is null)
        {
            return StaticUnits(srid);
        }

        if (await classifier.IsGeographicAsync(srid, cancellationToken).ConfigureAwait(false))
        {
            return CrsUnits.Geographic;
        }

        var factor = await classifier.TryResolveLinearUnitFactorAsync(srid, cancellationToken).ConfigureAwait(false);
        return CrsUnits.Projected(factor ?? CrsLinearUnitFactor.LinearUnitToMeters(srid));
    }

    public async ValueTask<Geometry?> ReprojectAsync(Geometry geometry, int toSrid, CancellationToken cancellationToken)
    {
        if (scopes is null)
        {
            return await GeometryReprojector.InMemory.ReprojectAsync(geometry, toSrid, cancellationToken).ConfigureAwait(false);
        }

        await using var scope = scopes.CreateAsyncScope();
        return await GeometryReprojector.From(scope.ServiceProvider)
            .ReprojectAsync(geometry, toSrid, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<MeasureOutcome> MeasureAsync(MeasureRequest request, CancellationToken cancellationToken)
    {
        var inputs = request.Inputs;
        var units = await ResolveUnitsAsync(inputs.Srid, cancellationToken).ConfigureAwait(false);
        if (inputs.IsGeodesic || units.IsWebMercator)
        {
            var geodetic = MeasuresOnWgs84Unchanged(units, inputs.Srid)
                ? request.Geometry
                : await ReprojectAsync(request.Geometry, GeometryReprojector.GeodeticSrid, cancellationToken).ConfigureAwait(false);
            return geodetic is null
                ? MeasureOutcome.Unprojectable(inputs.Srid)
                : new MeasureOutcome(request.Measure.Geodesic(geodetic) / inputs.MetersPerUnit, inputs.Unit, null);
        }

        if (units.IsGeographic)
        {
            if (inputs.HasExplicitUnit)
            {
                return new MeasureOutcome(
                    double.NaN,
                    string.Empty,
                    $"unit '{inputs.Unit}' is not supported for planar calculations on geographic SRID {inputs.Srid}; "
                    + $"set geodesic=true or omit 'unit' to receive {request.Measure.CrsUnitLabel}");
            }

            return new MeasureOutcome(request.Measure.Planar(request.Geometry), request.Measure.CrsUnitLabel, null);
        }

        var planar = request.Measure.Planar(request.Geometry);

        var inMeters = planar * Math.Pow(units.MetersPerUnit, request.Measure.UnitExponent);
        return new MeasureOutcome(inMeters / inputs.MetersPerUnit, inputs.Unit, null);
    }

    public static bool MeasuresOnWgs84Unchanged(CrsUnits units, int srid)
        => units.IsGeographic
            && (GeographicSridClassifier.IsGeodesicDistanceSafeSrid(srid) || GeographicSridClassifier.IsWgs84AlignedSrid(srid));

    private static CrsUnits StaticUnits(int srid)
    {
        if (SpatialReferenceExtensions.IsWebMercatorSrid(srid))
        {
            return CrsUnits.WebMercator;
        }

        return GeodesicGeometryOperations.IsGeographicSrid(srid)
            ? CrsUnits.Geographic
            : CrsUnits.Projected(CrsLinearUnitFactor.LinearUnitToMeters(srid));
    }
}
