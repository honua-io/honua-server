// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Routing.Features.Routing.Domain;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.GeoServices.NAServer;

internal readonly record struct NAServerInputCaps(
    int MaxStops,
    int MaxFacilities,
    int MaxBreaks,
    int MaxBarriers,
    int MaxIncidents = 1000,
    int MaxClosestFacilities = 1000,
    int MaxOrigins = 1000,
    int MaxDestinations = 1000,
    int MaxLocationAllocationFacilities = 1000,
    int MaxDemandPoints = 1000,
    int MaxSolvePairs = 10_000,
    double MaxServiceAreaBreakMinutes = 60,
    int MaxVerticesPerBarrier = RoutingBarrierValidation.DefaultMaxVerticesPerBarrier,
    int MaxTotalBarrierVertices = RoutingBarrierValidation.DefaultMaxTotalBarrierVertices,
    int MaxPartsPerBarrier = RoutingBarrierValidation.DefaultMaxPartsPerBarrier)
{
    public static NAServerInputCaps Default => new(1000, 1000, 50, 1000);

    public static NAServerInputCaps FromConfiguration(
        RoutingConfiguration configuration,
        LimitsOptions? limits = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configPerBarrier = configuration.MaxVerticesPerBarrier > 0
            ? configuration.MaxVerticesPerBarrier
            : RoutingBarrierValidation.DefaultMaxVerticesPerBarrier;
        var maxVerticesPerBarrier = limits?.Geometry.MaxVerticesPerGeometry is > 0
            ? Math.Min(configPerBarrier, limits.Geometry.MaxVerticesPerGeometry)
            : configPerBarrier;
        var maxTotalBarrierVertices = configuration.MaxTotalBarrierVertices > 0
            ? configuration.MaxTotalBarrierVertices
            : RoutingBarrierValidation.DefaultMaxTotalBarrierVertices;
        var maxPartsPerBarrier = configuration.MaxPartsPerBarrier > 0
            ? configuration.MaxPartsPerBarrier
            : RoutingBarrierValidation.DefaultMaxPartsPerBarrier;
        return new NAServerInputCaps(
            configuration.MaxStops,
            configuration.MaxFacilities,
            configuration.MaxBreaks,
            configuration.MaxBarriers,
            configuration.MaxIncidents,
            configuration.MaxClosestFacilities,
            configuration.MaxOrigins,
            configuration.MaxDestinations,
            configuration.MaxLocationAllocationFacilities,
            configuration.MaxDemandPoints,
            configuration.MaxSolvePairs,
            configuration.MaxTravelTimeAreaMinutes,
            maxVerticesPerBarrier,
            maxTotalBarrierVertices,
            maxPartsPerBarrier);
    }
}

internal static partial class NAServerParameterTranslation
{
    public const int DefaultSrid = 4326;

    internal sealed class NAServerParameterException(string message) : Exception(message);

    public static LocationAllocationSolveRequest BuildLocationAllocationSolveRequest(
        IReadOnlyDictionary<string, string> parameters)
        => BuildLocationAllocationSolveRequest(parameters, NAServerInputCaps.Default);

    public static LocationAllocationSolveRequest BuildLocationAllocationSolveRequest(
        IReadOnlyDictionary<string, string> parameters,
        NAServerInputCaps caps)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        RejectUnsupportedSolveOptions(parameters);

        var outSrid = ParseOutSr(parameters);
        var inSrid = ParseInSr(parameters, outSrid, "facilities", "demandPoints");

        var facilities = ParsePoints(GetValue(parameters, "facilities"), "facilities");
        if (facilities.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one candidate 'facilities' point is required to solve location-allocation.");
        }

        if (facilities.Count > caps.MaxLocationAllocationFacilities)
        {
            throw new NAServerParameterException(
                $"'facilities' count {facilities.Count} exceeds the maximum of {caps.MaxLocationAllocationFacilities}.");
        }

        var demandPoints = ParseDemandPoints(GetValue(parameters, "demandPoints"));
        if (demandPoints.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one 'demandPoints' point is required to solve location-allocation.");
        }

        if (demandPoints.Count > caps.MaxDemandPoints)
        {
            throw new NAServerParameterException(
                $"'demandPoints' count {demandPoints.Count} exceeds the maximum of {caps.MaxDemandPoints}.");
        }

        EnsureSolvePairs(
            RoutingSolveBudget.MatrixPairCount(facilities.Count, demandPoints.Count),
            caps,
            "Location allocation");

        var problemType = ParseLocationAllocationProblemType(GetValue(parameters, "problemType"));
        var facilitiesToFind = ParsePositiveInt(
            GetValue(parameters, "numberFacilitiesToFind"), "numberFacilitiesToFind") ?? 1;
        var cutoff = ParseCutoff(parameters, "impedanceCutoff", "defaultCutoff");
        if (problemType == LocationAllocationProblemType.MinimizeFacilities && cutoff is null)
        {
            throw new NAServerParameterException(
                "location-allocation problem type 'esriMFPMinimizeFacilities' requires " +
                "'impedanceCutoff' or 'defaultCutoff' so demand coverage is bounded.");
        }

        var barriers = ParseBarriers(parameters, caps);
        var travelMode = ParseTravelMode(parameters);

        return new LocationAllocationSolveRequest(
            facilities,
            demandPoints,
            problemType,
            facilitiesToFind,
            cutoff,
            outSrid)
        {
            InSrid = inSrid,
            Barriers = barriers,
            TravelMode = travelMode,
        };
    }

    public static ClosestFacilityTravelDirection ParseClosestFacilityTravelDirection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ClosestFacilityTravelDirection.ToFacility;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "esriNATravelDirectionFromFacility", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "1", StringComparison.Ordinal))
        {
            return ClosestFacilityTravelDirection.FromFacility;
        }

        if (string.Equals(trimmed, "esriNATravelDirectionToFacility", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "0", StringComparison.Ordinal))
        {
            return ClosestFacilityTravelDirection.ToFacility;
        }

        throw new NAServerParameterException(
            $"'travelDirection' value '{value}' is not recognized. Use " +
            "'esriNATravelDirectionToFacility' or 'esriNATravelDirectionFromFacility'.");
    }

    public static LocationAllocationProblemType ParseLocationAllocationProblemType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return LocationAllocationProblemType.MinimizeImpedance;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "esriMFPMinimizeImpedance", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "MinimizeImpedance", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "0", StringComparison.Ordinal))
        {
            return LocationAllocationProblemType.MinimizeImpedance;
        }

        if (string.Equals(trimmed, "esriMFPMaximizeCoverage", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "MaximizeCoverage", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "1", StringComparison.Ordinal))
        {
            return LocationAllocationProblemType.MaximizeCoverage;
        }

        if (string.Equals(trimmed, "esriMFPMinimizeFacilities", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "MinimizeFacilities", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Minimize Facilities", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "2", StringComparison.Ordinal))
        {
            return LocationAllocationProblemType.MinimizeFacilities;
        }

        throw new NAServerParameterException(
            $"location-allocation problem type '{value}' is not supported. Supported types: " +
            "esriMFPMinimizeImpedance, esriMFPMaximizeCoverage, esriMFPMinimizeFacilities. " +
            "Maximize Attendance requires impedance-transformation inputs; Maximize Capacitated " +
            "Coverage requires facility capacities; market-share objectives require competitor " +
            "facilities and attractiveness weights.");
    }

    private static OdLineOutputType ParseOdOutputType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return OdLineOutputType.NoLines;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "esriNAODOutputNoLines", StringComparison.OrdinalIgnoreCase))
        {
            return OdLineOutputType.NoLines;
        }

        if (string.Equals(trimmed, "esriNAODOutputStraightLines", StringComparison.OrdinalIgnoreCase))
        {
            return OdLineOutputType.StraightLines;
        }

        if (string.Equals(trimmed, "esriNAODOutputTrueShape", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "esriNAODOutputTrueShapeWithMeasure", StringComparison.OrdinalIgnoreCase))
        {
            throw new NAServerParameterException(
                $"'outputType' value '{value}' is not implemented: true-shape OD lines require " +
                "provider path geometry. Use 'esriNAODOutputNoLines' or 'esriNAODOutputStraightLines'.");
        }

        throw new NAServerParameterException(
            $"'outputType' value '{value}' is not supported. Use 'esriNAODOutputNoLines' " +
            "or 'esriNAODOutputStraightLines'.");
    }

    private static string? GetValue(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var value) ? value : null;

    public static NAServerLengthUnit ParseDirectionsLengthUnits(IReadOnlyDictionary<string, string> parameters)
    {
        var value = GetValue(parameters, "directionsLengthUnits");
        if (string.IsNullOrWhiteSpace(value))
        {
            return NAServerLengthUnit.DefaultDirections;
        }

        return NAServerLengthUnit.Supported.FirstOrDefault(
                unit => unit.WireName.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new NAServerParameterException(
                $"'directionsLengthUnits' value '{value}' is not supported. Use one of: "
                + string.Join(", ", NAServerLengthUnit.Supported.Select(static unit => unit.WireName)) + ".");
    }

    public static ServiceAreaTravelDirection ParseTravelDirection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ServiceAreaTravelDirection.FromFacility;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "esriNATravelDirectionToFacility", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "1", StringComparison.Ordinal))
        {
            return ServiceAreaTravelDirection.ToFacility;
        }

        if (string.Equals(trimmed, "esriNATravelDirectionFromFacility", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "0", StringComparison.Ordinal))
        {
            return ServiceAreaTravelDirection.FromFacility;
        }

        throw new NAServerParameterException(
            $"'travelDirection' value '{value}' is not recognized. Use " +
            "'esriNATravelDirectionFromFacility' or 'esriNATravelDirectionToFacility'.");
    }

    public static IReadOnlyList<double> ParseBreaks(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var parts = value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var breaks = new SortedSet<double>();
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                || !double.IsFinite(parsed))
            {
                throw new NAServerParameterException(
                    $"'defaultBreaks' value '{part}' is not a valid finite number.");
            }

            if (parsed > 0)
            {
                breaks.Add(parsed);
            }
        }

        return [.. breaks];
    }
}
