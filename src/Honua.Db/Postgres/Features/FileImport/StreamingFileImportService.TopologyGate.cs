// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Geometries.Utilities;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private TopologyGateResult ApplyTopologyValidityGate(NtsGeometry geometry, GeometryRepairTally repairTally)
    {
        if (_limits.GeometryValidityMode == ValidationMode.Accept
            || geometry.OgcGeometryType is not (NetTopologySuite.Geometries.OgcGeometryType.Polygon
                or NetTopologySuite.Geometries.OgcGeometryType.MultiPolygon
                or NetTopologySuite.Geometries.OgcGeometryType.GeometryCollection))
        {
            return new TopologyGateResult { Geometry = geometry };
        }

        var coordinatesFinite = _limits.ValidateGeometry || ValidateCoordinates(geometry);
        if (!coordinatesFinite || geometry.IsValid)
        {
            return new TopologyGateResult { Geometry = geometry };
        }

        if (_limits.GeometryValidityMode == ValidationMode.Strict)
        {
            return RejectInvalidTopology(repairTally);
        }

        return RepairInvalidTopology(geometry, repairTally);
    }

    private TopologyGateResult RejectInvalidTopology(GeometryRepairTally repairTally)
    {
        if (_limits.SkipInvalidGeometry)
        {
            ImportLog.GeometryInvalidSkipped(_logger);
            return TopologyGateResult.Skipped(WkbGateResult.Skip(
                repairTally, GateIssue.Rejected(ImportRowCategories.InvalidGeometry, GateReasons.InvalidTopology)));
        }

        throw new InvalidOperationException(
            "Geometry validation failed: geometry topology is invalid (self-intersection, ring orientation, or hole placement).");
    }

    private TopologyGateResult RepairInvalidTopology(NtsGeometry geometry, GeometryRepairTally repairTally)
    {
        if (ImportGeometryRepair.LimitReason(geometry) is { } tooComplex)
        {
            return TopologyGateResult.Skipped(SkipTooLarge(repairTally, tooComplex));
        }

        var repair = TryRepairTopology(geometry, repairTally);
        if (repair.Skip is not null)
        {
            return repair;
        }

        var repaired = repair.Geometry!;
        repaired.SRID = geometry.SRID;
        if (OverSizeLimit(repaired, repairTally, "Repaired") is { } repairedTooLarge)
        {
            return TopologyGateResult.Skipped(repairedTooLarge);
        }

        return new TopologyGateResult { Geometry = repaired, RepairIssue = GateIssue.Repaired };
    }

    private TopologyGateResult TryRepairTopology(NtsGeometry geometry, GeometryRepairTally repairTally)
    {
        NtsGeometry? repaired;
        try
        {
            // The same structure rule as PostGIS ST_MakeValid with method=structure: no area is gained.
            repaired = GeometryFixer.Fix(geometry);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SkipOrThrowRepairFailure(repairTally, "Geometry repair failed.", ex);
        }

        if (repaired == null || repaired.IsEmpty)
        {
            return SkipOrThrowRepairEmpty(repairTally);
        }

        // For pathological input the fixer can return a shape that is still invalid.
        if (!repaired.IsValid)
        {
            return SkipOrThrowRepairStillInvalid(repairTally);
        }

        return new TopologyGateResult { Geometry = repaired };
    }

    private TopologyGateResult SkipOrThrowRepairFailure(GeometryRepairTally repairTally, string message, Exception ex)
    {
        if (_limits.SkipInvalidGeometry)
        {
            ImportLog.GeometryRepairFailedSkipped(_logger, ex);
            return TopologyGateResult.Skipped(WkbGateResult.Skip(repairTally, Unrepairable));
        }

        throw new InvalidOperationException(message, ex);
    }

    private TopologyGateResult SkipOrThrowRepairEmpty(GeometryRepairTally repairTally)
    {
        if (_limits.SkipInvalidGeometry)
        {
            ImportLog.GeometryRepairEmptySkipped(_logger);
            return TopologyGateResult.Skipped(WkbGateResult.Skip(repairTally, Unrepairable));
        }

        throw new InvalidOperationException("Geometry repair produced an empty geometry.");
    }

    private TopologyGateResult SkipOrThrowRepairStillInvalid(GeometryRepairTally repairTally)
    {
        if (_limits.SkipInvalidGeometry)
        {
            ImportLog.GeometryInvalidSkipped(_logger);
            return TopologyGateResult.Skipped(WkbGateResult.Skip(repairTally, Unrepairable));
        }

        throw new InvalidOperationException("Geometry repair did not produce a valid geometry.");
    }
}
