// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Buffer;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

internal enum BufferBudgetCrsKind
{
    Projected,
    WebMercator,
    Geographic
}

internal readonly record struct BufferBudgetContext(BufferBudgetCrsKind Kind, double MetersPerNativeUnit)
{
    private const double MeanEarthRadiusMeters = 6_371_000d;

    public static BufferBudgetContext Projected(double metersPerNativeUnit)
        => new(BufferBudgetCrsKind.Projected, metersPerNativeUnit);

    public static BufferBudgetContext WebMercator()
        => new(BufferBudgetCrsKind.WebMercator, 1.0);

    public static BufferBudgetContext Geographic(double metersPerNativeUnit)
        => new(BufferBudgetCrsKind.Geographic, metersPerNativeUnit);

    public static BufferBudgetContext GeographicDegrees()
        => Geographic(MeanEarthRadiusMeters * Math.PI / 180d);
}

// Overlay, union, cut, repair and relation node their inputs: every place where two segments
// cross becomes a vertex, and the engine holds all of them at once. Inputs within the vertex
// limits can still cross each other about n²/4 times. Before one of these operations runs, the
// pairs of segments that could cross are counted (Limits:Geometry:MaxOverlayCandidatePairs, a
// quarter of it for a caller that is not signed in), and the operation is refused past that
// number before the engine is called. Each engine call is checked on its own: the arrangement
// of one call is released before the next is built.
internal sealed class GeometryServiceOverlayBudget
{
    internal const int NotSignedInDivisor = 4;

    // The upper end of the option's valid range, applied here as well so that an unvalidated
    // configuration cannot widen the budget.
    internal const long PerOperationCeiling = 50_000_000;

    internal const string RefusalMessage =
        "The geometries cross each other in more places than this service computes in one operation. Send simpler or fewer geometries.";

    private const double MeanEarthRadiusMeters = 6_371_000d;
    private const double Wgs84SemiMajorMeters = 6_378_137d;
    private const double WebMercatorMaxAbsoluteLatitudeDegrees = 85.0511287798066d;
    private static readonly double _webMercatorMaxAbsoluteY =
        Wgs84SemiMajorMeters * Math.Log(Math.Tan((Math.PI / 4d) + (WebMercatorMaxAbsoluteLatitudeDegrees * Math.PI / 360d)));

    private static readonly long _defaultPerOperation = new GeometryLimits().MaxOverlayCandidatePairs;

    internal GeometryServiceOverlayBudget(long perOperation)
    {
        PerOperation = Math.Max(perOperation, 1);
    }

    public long PerOperation { get; }

    public static GeometryServiceOverlayBudget Create(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var configured = context.RequestServices
            .GetService<IOptions<LimitsOptions>>()?.Value.Geometry.MaxOverlayCandidatePairs;
        var perOperation = configured is > 0
            ? Math.Min(configured.Value, PerOperationCeiling)
            : _defaultPerOperation;
        return new GeometryServiceOverlayBudget(
            GeometryServiceCallers.Of(context) == GeometryServiceCaller.SignedIn
                ? perOperation
                : perOperation / NotSignedInDivisor);
    }

    // Refuses the operation when its inputs could cross in more places than the budget allows.
    public void Check(params Geometry[] inputs)
    {
        if (OverlayCandidatePairs.Count(inputs, PerOperation) > PerOperation)
        {
            throw new GeometryServiceLimitException(RefusalMessage);
        }
    }

    public void Check(params byte[][] inputWkbs)
    {
        ArgumentNullException.ThrowIfNull(inputWkbs);
        var reader = new WKBReader();
        Check(Array.ConvertAll(inputWkbs, reader.Read));
    }

    public void CheckBuffer(byte[] inputWkb, double distanceMeters, BufferBudgetContext crs)
    {
        ArgumentNullException.ThrowIfNull(inputWkb);
        var geometry = new WKBReader().Read(inputWkb);
        Check(geometry);
        if (!double.IsFinite(distanceMeters))
        {
            throw new ArgumentException("Buffer distance must be finite.");
        }

        if (distanceMeters == 0d || geometry.IsEmpty || geometry.EnvelopeInternal.IsNull)
        {
            return;
        }

        if (crs.Kind == BufferBudgetCrsKind.Geographic)
        {
            var localMetric = ToGeographicLocalMetricCopy(geometry, crs.MetersPerNativeUnit);
            CheckBufferCurves(localMetric, distanceMeters, new BufferParameters());
            return;
        }

        var preflightDistance = crs.Kind == BufferBudgetCrsKind.WebMercator
            ? ScaleMetersForWebMercator(geometry.EnvelopeInternal, distanceMeters)
            : ConvertMetersToNativeUnits(distanceMeters, crs.MetersPerNativeUnit);
        if (!double.IsFinite(preflightDistance))
        {
            throw new ArgumentException("Buffer distance overflows after unit conversion.");
        }

        CheckBufferCurves(geometry, preflightDistance, new BufferParameters());
    }

    private static double ConvertMetersToNativeUnits(double distanceMeters, double metersPerNativeUnit)
    {
        var factor = double.IsFinite(metersPerNativeUnit) && metersPerNativeUnit > 0d
            ? metersPerNativeUnit
            : 1.0;
        return distanceMeters / factor;
    }

    private static double ScaleMetersForWebMercator(Envelope envelope, double distanceMeters)
    {
        // PostGIS buffers Web Mercator inputs on the spheroid; use max |y| so a vertex
        // near the equator cannot lower the conservative sec(lat) = cosh(y / R) factor.
        var maxAbsY = Math.Max(Math.Abs(envelope.MinY), Math.Abs(envelope.MaxY));
        var clampedY = Math.Min(maxAbsY, _webMercatorMaxAbsoluteY);
        return distanceMeters * Math.Cosh(clampedY / Wgs84SemiMajorMeters);
    }

    private static Geometry ToGeographicLocalMetricCopy(Geometry geometry, double metersPerNativeUnit)
    {
        var envelope = geometry.EnvelopeInternal;
        var unitMeters = double.IsFinite(metersPerNativeUnit) && metersPerNativeUnit > 0d
            ? metersPerNativeUnit
            : MeanEarthRadiusMeters * Math.PI / 180d;
        var angularUnitRadians = unitMeters / MeanEarthRadiusMeters;
        var maxAbsLatRadians = Math.Min(
            Math.Max(Math.Abs(envelope.MinY), Math.Abs(envelope.MaxY)) * angularUnitRadians,
            Math.PI / 2d);
        var cosLat = Math.Max(Math.Cos(maxAbsLatRadians), 1e-3d);
        var copy = geometry.Copy();
        copy.Apply(new LocalMetricFilter(new LocalMetricFrame(envelope.Centre.X, envelope.Centre.Y, unitMeters * cosLat, unitMeters)));
        copy.GeometryChanged();
        return copy;
    }

    private sealed class LocalMetricFilter(LocalMetricFrame frame)
        : ICoordinateSequenceFilter
    {
        public bool Done => false;
        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            var x = (seq.GetX(i) - frame.OriginX) * frame.MetersPerX;
            var y = (seq.GetY(i) - frame.OriginY) * frame.MetersPerY;
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new ArgumentException("Buffer geometry overflows during unit conversion.");
            }

            seq.SetX(i, x);
            seq.SetY(i, y);
        }
    }

    private readonly record struct LocalMetricFrame(double OriginX, double OriginY, double MetersPerX, double MetersPerY);

    // A buffer nodes the offset curves it draws around its input, not the input, and those curves
    // can cross each other far more often than the input does. The same curves the buffer engine
    // nodes are drawn and counted first, and the buffer is refused past the budget. The engine's
    // reduced-precision retries after a noding failure are not counted separately.
    public Geometry Buffer(Geometry geometry, double distance, BufferParameters bufferParameters)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        CheckBufferCurves(geometry, distance, bufferParameters);
        return BufferOp.Buffer(geometry, distance, bufferParameters);
    }

    private void CheckBufferCurves(Geometry geometry, double distance, BufferParameters bufferParameters)
    {
        // The curve builder dereferences its elevation model; a default one leaves X and Y unchanged.
        var curves = new BufferCurveSetBuilder(
            geometry, distance, geometry.PrecisionModel, new NetTopologySuite.Algorithm.ElevationModel(), bufferParameters).GetCurves();
        if (OverlayCandidatePairs.CountLines(curves.Select(static curve => curve.Coordinates), PerOperation) > PerOperation)
        {
            throw new GeometryServiceLimitException(RefusalMessage);
        }
    }
}
