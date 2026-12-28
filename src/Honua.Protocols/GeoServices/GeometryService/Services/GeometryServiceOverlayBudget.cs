// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Geometries;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Buffer;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

// Overlay, union, cut, repair and relation node their inputs: every place where two segments
// cross becomes a vertex, and the engine holds all of them at once. Inputs within the vertex
// limits can still cross each other about n²/4 times. Before one of these operations runs, the
// pairs of segments that could cross are counted (Limits:Geometry:MaxOverlayCandidatePairs, a
// quarter of it for a caller that is not signed in), and the operation is refused past that
// number before the engine is called. Each engine call is checked on its own, because the arrangement
// of one call is released before the next is built, and the calls computed in this process also share
// a total.
internal sealed class GeometryServiceOverlayBudget
{
    internal const int NotSignedInDivisor = 4;

    // The upper end of the option's valid range, applied here as well so that an unvalidated
    // configuration cannot widen the budget.
    internal const long PerOperationCeiling = 50_000_000;

    internal const string RefusalMessage =
        "The geometries cross each other in more places than this service computes in one operation. Send simpler or fewer geometries.";

    // The operations a request computes in this process may count this many operations' worth of pairs in
    // total and read this many vertices. They may add the other numbers of vertices at crossings, in one
    // operation and in total.
    internal const int OperationsPerRequest = 4;
    internal const long MaxVerticesPerRequest = 100_000;
    internal const long MaxAddedVertices = 100_000;
    internal const long MaxAddedVerticesPerRequest = 400_000;
    internal const long MaxBufferCurveVertices = 2_000_000;

    // An overlay compares the areas with each other, and looks for the area around each hole of its
    // result among all areas, one by one. Finding the area of a hole takes as long as this many
    // comparisons of two areas.
    internal const long MaxAreaComparisonsPerRequest = 450_000_000;
    private const int ComparisonsPerHole = 15;

    // An area that crosses itself has no inside to join. The engine tries again with rounded coordinates,
    // which helps when the crossings are rounding errors, but not when there are many.
    internal const long MaxSelfContactsPerRequest = 5_000;

    private static readonly long _defaultPerOperation = new GeometryLimits().MaxOverlayCandidatePairs;

    private readonly CancellationToken _cancellationToken;
    private long _remainingPairs;
    private long _remainingVertices = MaxVerticesPerRequest;
    private long _remainingAddedVertices = MaxAddedVerticesPerRequest;
    private long _remainingAreaComparisons = MaxAreaComparisonsPerRequest;
    private long _remainingSelfContacts = MaxSelfContactsPerRequest;

    internal GeometryServiceOverlayBudget(long perOperation, CancellationToken cancellationToken = default)
    {
        PerOperation = Math.Max(perOperation, 1);
        _remainingPairs = PerOperation * OperationsPerRequest;
        _cancellationToken = cancellationToken;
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
                : perOperation / NotSignedInDivisor,
            TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));
    }

    // Refuses the operation when its inputs could cross in more places than the budget allows.
    public void Check(params Geometry[] inputs)
    {
        EnsureWithinOneOperation(OverlayCandidatePairs.Count(inputs, PerOperation));
    }

    public void Check(params byte[][] inputWkbs)
    {
        ArgumentNullException.ThrowIfNull(inputWkbs);
        var reader = new WKBReader();
        Check(Array.ConvertAll(inputWkbs, reader.Read));
    }

    public void CheckRequestVertices(IReadOnlyList<Geometry> geometries)
    {
        ArgumentNullException.ThrowIfNull(geometries);
        _cancellationToken.ThrowIfCancellationRequested();
        TakeVertices(geometries.Sum(static geometry => (long)geometry.NumPoints));
    }

    public void CheckCumulative(params Geometry[] inputs)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        TakePairs(OverlayCandidatePairs.Count(inputs, PerOperation));
    }

    // Checks an overlay that is computed in this process, and stops a request that was cancelled before
    // its next overlay starts.
    public void CheckInProcess(params Geometry[] inputs)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        TakeVertices(inputs.Sum(static input => (long)input.NumPoints));
        TakePairs(OverlayCandidatePairs.Count(inputs, PerOperation));
        var added = OverlayCandidatePairs.CountAddedVertices(inputs, MaxAddedVertices);
        TakeAddedVertices(added);
        var areas = inputs.SelectMany(PolygonExtracter.GetPolygons).Cast<Polygon>().ToArray();
        TakeAreaComparisons(areas, added);
        TakeSelfContacts(areas);
    }

    public void CheckBuffer(byte[] inputWkb, double distance)
    {
        ArgumentNullException.ThrowIfNull(inputWkb);
        var geometry = new WKBReader().Read(inputWkb);
        Check(geometry);
        if (!double.IsFinite(distance))
        {
            throw new ArgumentException("Buffer distance must be finite.");
        }

        if (distance != 0d)
        {
            CheckBufferCurves(geometry, distance, new BufferParameters());
        }
    }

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
        _cancellationToken.ThrowIfCancellationRequested();
        var polygonCount = (long)PolygonExtracter.GetPolygons(geometry).Count;
        if (polygonCount > 1)
        {
            var partPairs = polygonCount * (polygonCount - 1) / 2;
            EnsureWithinOneOperation(partPairs);
        }

        if (EstimateBufferCurveVertices(geometry, bufferParameters) > MaxBufferCurveVertices)
        {
            throw new GeometryServiceLimitException(
                "Buffering these geometries would generate more offset curve vertices than this service computes in one operation. Send simpler or fewer geometries.");
        }

        // The curve builder dereferences its elevation model; a default one leaves X and Y unchanged.
        var curves = new BufferCurveSetBuilder(
            geometry, distance, geometry.PrecisionModel, new NetTopologySuite.Algorithm.ElevationModel(), bufferParameters).GetCurves();
        TakePairs(OverlayCandidatePairs.CountLines(curves.Select(static curve => curve.Coordinates), PerOperation));
    }

    private static long EstimateBufferCurveVertices(Geometry geometry, BufferParameters bufferParameters)
    {
        var quadrants = Math.Max(bufferParameters.QuadrantSegments, 1);
        long total = 0;
        for (var i = 0; i < geometry.NumGeometries; i++)
        {
            var part = geometry.GetGeometryN(i);
            total += part switch
            {
                Point => (4L * quadrants) + 1,
                GeometryCollection => EstimateBufferCurveVertices(part, bufferParameters),
                _ => (long)part.NumPoints * (quadrants + 2),
            };
        }

        return total;
    }

    private void EnsureWithinOneOperation(long pairs)
    {
        if (pairs > PerOperation)
        {
            throw new GeometryServiceLimitException(RefusalMessage);
        }
    }

    private void TakeVertices(long vertices)
    {
        _remainingVertices -= vertices;
        if (_remainingVertices < 0)
        {
            throw new GeometryServiceLimitException(
                $"The geometries this request joins have more than {MaxVerticesPerRequest} vertices in total. Send simpler or fewer geometries.");
        }
    }

    private void TakePairs(long pairs)
    {
        EnsureWithinOneOperation(pairs);
        _remainingPairs -= pairs;
        if (_remainingPairs < 0)
        {
            throw new GeometryServiceLimitException(
                $"The geometries of this request have more than {PerOperation * OperationsPerRequest} pairs of segments that could cross in total. Send simpler or fewer geometries.");
        }
    }

    private void TakeAddedVertices(long added)
    {
        if (added > MaxAddedVertices)
        {
            throw new GeometryServiceLimitException(
                $"The geometries cross each other at more than {MaxAddedVertices} vertices. Send simpler or fewer geometries.");
        }

        _remainingAddedVertices -= added;
        if (_remainingAddedVertices < 0)
        {
            throw new GeometryServiceLimitException(
                $"The geometries of this request cross each other at more than {MaxAddedVerticesPerRequest} vertices in total. Send simpler or fewer geometries.");
        }
    }

    private void TakeSelfContacts(Polygon[] areas)
    {
        foreach (var area in areas)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _remainingSelfContacts -= JoinedAreaHoles.CountSelfContacts(area, _remainingSelfContacts);
            if (_remainingSelfContacts < 0)
            {
                throw new GeometryServiceLimitException(
                    $"The geometries of this request cross or touch themselves in more than {MaxSelfContactsPerRequest} places in total. Send geometries that do not cross themselves, or fewer geometries.");
            }
        }
    }

    private void TakeAreaComparisons(Polygon[] areas, long addedVertices)
    {
        _remainingAreaComparisons -= areas.Length * (areas.Length + (JoinedAreaHoles.CountAtMost(areas, addedVertices) * ComparisonsPerHole));
        if (_remainingAreaComparisons < 0)
        {
            throw new GeometryServiceLimitException(
                $"Joining the geometries of this request takes more than {MaxAreaComparisonsPerRequest} comparisons of their areas and holes in total. Send fewer areas per class or fewer classes.");
        }
    }
}
