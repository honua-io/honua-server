// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Geometries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Buffer;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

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
        // The curve builder dereferences its elevation model; a default one leaves X and Y unchanged.
        var curves = new BufferCurveSetBuilder(
            geometry, distance, geometry.PrecisionModel, new NetTopologySuite.Algorithm.ElevationModel(), bufferParameters).GetCurves();
        if (OverlayCandidatePairs.CountLines(curves.Select(static curve => curve.Coordinates), PerOperation) > PerOperation)
        {
            throw new GeometryServiceLimitException(RefusalMessage);
        }
    }
}
