// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Geometries;
using NetTopologySuite.Features;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private readonly record struct WkbGateContext
    {
        public required GeometryWkbWriter WkbWriter { get; init; }
        public required GeometryRepairTally RepairTally { get; init; }
        public int TargetSrid { get; init; }
    }

    private WkbGateResult CreateWkb(IFeature feature, WkbGateContext context)
    {
        if (feature.Geometry == null)
        {
            return new WkbGateResult(null, null);
        }

        if (ValidateInputGeometry(feature.Geometry, context.RepairTally) is { } inputSkip)
        {
            return inputSkip;
        }

        var prepared = CutAndRepair(feature, feature.Geometry, context);
        if (prepared.Skip is { } preparationSkip)
        {
            return preparationSkip;
        }

        var fitted = ApplyTargetRangeFit(feature, prepared.Geometry!, context);
        if (fitted.Skip is { } fitSkip)
        {
            return fitSkip;
        }

        return FinalizeWkb(
            new WkbFinalizationContext { Feature = feature, Geometry = fitted.Geometry!, WkbWriter = context.WkbWriter, RepairTally = context.RepairTally },
            new GeometryGateTracking
            {
                WasCut = prepared.WasCut,
                FittedToTargetRange = fitted.FittedToTargetRange,
                SplitAtAntimeridian = prepared.SplitAtAntimeridian || fitted.SplitAtAntimeridian,
                RepairIssue = prepared.RepairIssue
            });
    }

    // An uncut crossing shape reads as its wide complement, so validity is judged after the cut.
    private GeometryPreparationResult CutAndRepair(IFeature feature, NtsGeometry geometry, WkbGateContext context)
    {
        if (RepairUnwrapped(feature, geometry, context) is { } repaired)
        {
            return repaired;
        }

        var cut = TryApplyAntimeridianCut(feature, geometry, context);
        if (cut.Skip is not null)
        {
            return cut;
        }

        var topology = ApplyTopologyValidityGate(cut.Geometry!, context.RepairTally);
        return cut with { Geometry = topology.Geometry, Skip = topology.Skip, RepairIssue = topology.RepairIssue };
    }

    // The cutter leaves an invalid crossing polygon alone, and repairing it as written would keep the wrong area. It is
    // repaired in unwrapped longitudes and then cut. Null when no crossing polygon needs that.
    private GeometryPreparationResult? RepairUnwrapped(IFeature feature, NtsGeometry geometry, WkbGateContext context)
    {
        if (_limits.GeometryValidityMode == ValidationMode.Accept
            || feature is IImportGeometrySource { HasPlanarEdges: true }
            || AntimeridianCutter.UnwrapStoredGeometry(geometry, context.TargetSrid) is not { IsValid: false } unwrapped)
        {
            return null;
        }

        var repair = ApplyTopologyValidityGate(unwrapped, context.RepairTally);
        if (repair.Skip is null && repair.RepairIssue is null)
        {
            return null;
        }

        // Parts written on either side of the antimeridian can overlap once they are cut, so the cut shape is judged again.
        var cut = repair.Skip is null ? AntimeridianCutter.CutUnwrapped(repair.Geometry!) : null;
        var stored = repair.Skip is not null ? repair
            : cut is not null ? ApplyTopologyValidityGate(cut, context.RepairTally)
            : SkipOrThrowRepairStillInvalid(context.RepairTally);
        if ((stored.Skip ?? OverSizeLimit(stored.Geometry!, context.RepairTally, "Cut")) is { } skip)
        {
            return GeometryPreparationResult.Skipped(skip);
        }

        return new GeometryPreparationResult
        {
            Geometry = stored.Geometry,
            WasCut = true,
            SplitAtAntimeridian = PartCount(cut!) > PartCount(repair.Geometry!) || HasPartAcrossAntimeridian(unwrapped),
            RepairIssue = repair.RepairIssue
        };
    }

    private WkbGateResult? ValidateInputGeometry(NtsGeometry geometry, GeometryRepairTally repairTally)
    {
        // Hard memory guard: reject oversized geometries on vertex/ring count before
        // materializing coordinate arrays or writing WKB.
        var sizeResult = ImportGeometrySizeGuard.Check(geometry, _limits.MaxVertices, _limits.MaxRings);
        if (!sizeResult.IsWithinLimits)
        {
            return SkipTooLarge(repairTally, sizeResult.Message ?? "Geometry exceeds import size limit.");
        }

        // Mixed vertex dimensions would store NaN elevations, so they are refused even when the
        // optional validation pass is off.
        var validationError = VertexDimensions.MixesZ(geometry) ? VertexDimensions.MixedZMessage
            : _limits.ValidateGeometry ? ValidateGeometry(geometry)
            : null;
        if (validationError is null)
        {
            return null;
        }

        if (_limits.SkipInvalidGeometry)
        {
            return WkbGateResult.Skip(repairTally, GateIssue.Rejected(ImportRowCategories.InvalidGeometry, validationError));
        }

        throw new InvalidOperationException($"Geometry validation failed: {validationError}");
    }

    private GeometryPreparationResult ApplyTargetRangeFit(
        IFeature feature,
        NtsGeometry geometry,
        WkbGateContext context)
    {
        if (FitToTargetRange(geometry, context.RepairTally, ImportTargetRange.For(feature, context.TargetSrid)) is not { } inRange)
        {
            return GeometryPreparationResult.Skipped(new WkbGateResult(null, OutsideTargetRange));
        }

        var fitted = !ReferenceEquals(inRange, geometry);
        if (fitted && OverSizeLimit(inRange, context.RepairTally, "Fitted") is { } fittedTooLarge)
        {
            return GeometryPreparationResult.Skipped(fittedTooLarge);
        }

        return new GeometryPreparationResult
        {
            Geometry = inRange,
            FittedToTargetRange = fitted,
            SplitAtAntimeridian = fitted && StraddlesAntimeridian(geometry.EnvelopeInternal)
        };
    }

    private GeometryPreparationResult TryApplyAntimeridianCut(
        IFeature feature,
        NtsGeometry geometry,
        WkbGateContext context)
    {
        var sourceGeometry = feature as IImportGeometrySource;
        if (sourceGeometry?.HasPlanarEdges == true || (!_limits.ValidateGeometry && !ValidateCoordinates(geometry)))
        {
            return new GeometryPreparationResult { Geometry = geometry };
        }

        var cut = AntimeridianCutter.TryCutStoredGeometry(geometry, context.TargetSrid);
        if (ReferenceEquals(cut, geometry))
        {
            return new GeometryPreparationResult { Geometry = geometry };
        }

        if (OverSizeLimit(cut, context.RepairTally, "Cut") is { } cutTooLarge)
        {
            return GeometryPreparationResult.Skipped(cutTooLarge);
        }

        return new GeometryPreparationResult
        {
            Geometry = cut,
            WasCut = true,
            SplitAtAntimeridian = PartCount(cut) > PartCount(geometry) || feature is RepairedSourceGeometryFeature { CrossesAntimeridian: true }
        };
    }

    private static int PartCount(NtsGeometry geometry)
        => geometry is NetTopologySuite.Geometries.GeometryCollection collection
            ? collection.Geometries.Sum(PartCount)
            : 1;

    // A repair can already have parted a shape at the antimeridian, so the cut then adds no part.
    private static bool HasPartAcrossAntimeridian(NtsGeometry unwrapped)
        => unwrapped is NetTopologySuite.Geometries.GeometryCollection collection
            ? collection.Geometries.Any(HasPartAcrossAntimeridian)
            : StraddlesAntimeridian(unwrapped.EnvelopeInternal);

    internal static bool StraddlesAntimeridian(NetTopologySuite.Geometries.Envelope envelope)
        => envelope is { MinX: < 180, MaxX: > 180 } or { MinX: < -180, MaxX: > -180 };

    private WkbGateResult FinalizeWkb(
        WkbFinalizationContext context,
        GeometryGateTracking tracking)
    {
        var writer = SelectWkbWriter(context.Geometry, context.WkbWriter, context.Feature as IImportGeometrySource);
        var wkb = writer.Write(context.Geometry);

        if (wkb.Length > _limits.MaxWkbSize)
        {
            if (_limits.SkipInvalidGeometry)
            {
                ImportLog.GeometryTooLargeSkipped(
                    _logger,
                    $"Geometry WKB size ({wkb.Length:N0} bytes) exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes).");
                return WkbGateResult.Skip(context.RepairTally, TooLarge(null));
            }

            throw new ImportGeometryTooLargeException(
                $"Geometry WKB size ({wkb.Length:N0} bytes) exceeds maximum allowed ({_limits.MaxWkbSize:N0} bytes). "
                + "Explode multipart features or simplify the geometry before importing.");
        }

        var repairIssue = RecordAcceptedGeometryOutcome(context, tracking);
        return new WkbGateResult(wkb, repairIssue) { SplitAtAntimeridian = tracking.SplitAtAntimeridian };
    }

    private static GateIssue? RecordAcceptedGeometryOutcome(
        WkbFinalizationContext context,
        GeometryGateTracking tracking)
    {
        if (tracking.WasCut)
        {
            // The cut shape carries the target SRID, so the insert does not transform its ordinates a second time.
            context.Feature.Geometry = context.Geometry;
        }

        var repairIssue = tracking.RepairIssue;
        if (repairIssue is not null)
        {
            context.RepairTally.Repaired++;
        }
        else if (context.Feature is RepairedSourceGeometryFeature)
        {
            context.RepairTally.Repaired++;
            repairIssue = GateIssue.Repaired;
        }

        if (tracking.FittedToTargetRange)
        {
            context.RepairTally.CountFittedToWebMercator();
        }

        if (tracking.SplitAtAntimeridian)
        {
            context.RepairTally.CountSplitAtAntimeridian();
        }

        return repairIssue;
    }

    private readonly record struct WkbFinalizationContext
    {
        public required IFeature Feature { get; init; }
        public required NtsGeometry Geometry { get; init; }
        public required GeometryWkbWriter WkbWriter { get; init; }
        public required GeometryRepairTally RepairTally { get; init; }
    }

    private readonly record struct GeometryPreparationResult
    {
        public NtsGeometry? Geometry { get; init; }
        public WkbGateResult? Skip { get; init; }
        public bool WasCut { get; init; }
        public bool FittedToTargetRange { get; init; }
        public bool SplitAtAntimeridian { get; init; }
        public GateIssue? RepairIssue { get; init; }

        public static GeometryPreparationResult Skipped(WkbGateResult skip) => new() { Skip = skip };
    }

    private readonly record struct GeometryGateTracking
    {
        public bool WasCut { get; init; }
        public bool FittedToTargetRange { get; init; }
        public bool SplitAtAntimeridian { get; init; }
        public GateIssue? RepairIssue { get; init; }
    }

    private readonly record struct TopologyGateResult
    {
        public NtsGeometry? Geometry { get; init; }
        public WkbGateResult? Skip { get; init; }
        public GateIssue? RepairIssue { get; init; }

        public static TopologyGateResult Skipped(WkbGateResult skip) => new() { Skip = skip };
    }
}
