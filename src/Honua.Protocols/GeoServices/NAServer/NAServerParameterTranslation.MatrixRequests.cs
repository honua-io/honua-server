// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Protocols.GeoServices.NAServer;

internal static partial class NAServerParameterTranslation
{
    public static RouteSolveRequest BuildRouteSolveRequest(IReadOnlyDictionary<string, string> parameters)
        => BuildRouteSolveRequest(parameters, NAServerInputCaps.Default);

    public static RouteSolveRequest BuildRouteSolveRequest(
        IReadOnlyDictionary<string, string> parameters,
        NAServerInputCaps caps)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        RejectUnsupportedSolveOptions(parameters);

        var outSrid = ParseOutSr(parameters);
        var inSrid = ParseInSr(parameters, outSrid, "stops");
        var stops = ParsePoints(GetValue(parameters, "stops"), "stops");
        if (stops.Count < 2)
        {
            throw new NAServerParameterException(
                "At least two 'stops' are required to solve a route.");
        }

        if (stops.Count > caps.MaxStops)
        {
            throw new NAServerParameterException(
                $"'stops' count {stops.Count} exceeds the maximum of {caps.MaxStops}.");
        }

        var barriers = ParseBarriers(parameters, caps);
        var travelMode = ParseTravelMode(parameters);

        return new RouteSolveRequest(stops, OutSrid: outSrid)
        {
            InSrid = inSrid,
            Barriers = barriers,
            TravelMode = travelMode,
        };
    }

    public static ServiceAreaSolveRequest BuildServiceAreaSolveRequest(IReadOnlyDictionary<string, string> parameters)
        => BuildServiceAreaSolveRequest(parameters, NAServerInputCaps.Default);

    public static ServiceAreaSolveRequest BuildServiceAreaSolveRequest(
        IReadOnlyDictionary<string, string> parameters,
        NAServerInputCaps caps)
        => BuildServiceAreaSolveRequest(parameters, caps, defaultInputSrid: null);

    internal static ServiceAreaSolveRequest BuildServiceAreaSolveRequest(
        IReadOnlyDictionary<string, string> parameters,
        NAServerInputCaps caps,
        int? defaultInputSrid)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        RejectUnsupportedSolveOptions(parameters);

        var outSrid = ParseOutSr(parameters);
        var inSrid = ParseInSr(parameters, defaultInputSrid ?? outSrid, "facilities");
        var facilities = ParsePoints(GetValue(parameters, "facilities"), "facilities");
        if (facilities.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one 'facilities' point is required to solve a service area.");
        }

        if (facilities.Count > caps.MaxFacilities)
        {
            throw new NAServerParameterException(
                $"'facilities' count {facilities.Count} exceeds the maximum of {caps.MaxFacilities}.");
        }

        var breaks = ParseBreaks(GetValue(parameters, "defaultBreaks"));
        if (breaks.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one positive value in 'defaultBreaks' is required to solve a service area.");
        }

        if (breaks.Count > caps.MaxBreaks)
        {
            throw new NAServerParameterException(
                $"'defaultBreaks' count {breaks.Count} exceeds the maximum of {caps.MaxBreaks}.");
        }

        if (breaks.Any(b => b > caps.MaxServiceAreaBreakMinutes))
        {
            throw new NAServerParameterException(
                $"'defaultBreaks' contains a value exceeding the maximum of {caps.MaxServiceAreaBreakMinutes.ToString(CultureInfo.InvariantCulture)} minutes.");
        }

        EnsureSolvePairs(
            RoutingSolveBudget.MatrixPairCount(facilities.Count, breaks.Count),
            caps,
            "Service area");

        var travelDirection = ParseTravelDirection(GetValue(parameters, "travelDirection"));
        var barriers = ParseBarriers(parameters, caps);
        var travelMode = ParseTravelMode(parameters);

        return new ServiceAreaSolveRequest(facilities, breaks, travelDirection, outSrid)
        {
            InSrid = inSrid,
            Barriers = barriers,
            TravelMode = travelMode,
        };
    }

    public static ClosestFacilitySolveRequest BuildClosestFacilitySolveRequest(
        IReadOnlyDictionary<string, string> parameters)
        => BuildClosestFacilitySolveRequest(parameters, NAServerInputCaps.Default);

    public static ClosestFacilitySolveRequest BuildClosestFacilitySolveRequest(
        IReadOnlyDictionary<string, string> parameters,
        NAServerInputCaps caps)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        RejectUnsupportedSolveOptions(parameters);

        var outSrid = ParseOutSr(parameters);
        var inSrid = ParseInSr(parameters, outSrid, "incidents", "facilities");

        var incidents = ParsePoints(GetValue(parameters, "incidents"), "incidents");
        if (incidents.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one 'incidents' point is required to solve closest facility.");
        }

        if (incidents.Count > caps.MaxIncidents)
        {
            throw new NAServerParameterException(
                $"'incidents' count {incidents.Count} exceeds the maximum of {caps.MaxIncidents}.");
        }

        var facilities = ParsePoints(GetValue(parameters, "facilities"), "facilities");
        if (facilities.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one 'facilities' point is required to solve closest facility.");
        }

        if (facilities.Count > caps.MaxClosestFacilities)
        {
            throw new NAServerParameterException(
                $"'facilities' count {facilities.Count} exceeds the maximum of {caps.MaxClosestFacilities}.");
        }

        var targetCount = ParsePositiveInt(GetValue(parameters, "defaultTargetFacilityCount"), "defaultTargetFacilityCount") ?? 1;
        if (targetCount > caps.MaxClosestFacilities)
        {
            throw new NAServerParameterException(
                $"'defaultTargetFacilityCount' {targetCount} exceeds the maximum of {caps.MaxClosestFacilities}.");
        }

        EnsureSolvePairs(
            RoutingSolveBudget.MatrixPairCount(incidents.Count, facilities.Count),
            caps,
            "Closest facility");
        var cutoff = ParseCutoff(parameters, "defaultCutoff", "cutoff");
        var direction = ParseClosestFacilityTravelDirection(GetValue(parameters, "travelDirection"));
        var barriers = ParseBarriers(parameters, caps);
        var travelMode = ParseTravelMode(parameters);

        return new ClosestFacilitySolveRequest(
            incidents,
            facilities,
            targetCount,
            cutoff,
            direction,
            outSrid)
        {
            InSrid = inSrid,
            Barriers = barriers,
            TravelMode = travelMode,
        };
    }

    public static OdCostMatrixSolveRequest BuildOdCostMatrixSolveRequest(
        IReadOnlyDictionary<string, string> parameters)
        => BuildOdCostMatrixSolveRequest(parameters, NAServerInputCaps.Default);

    public static OdCostMatrixSolveRequest BuildOdCostMatrixSolveRequest(
        IReadOnlyDictionary<string, string> parameters,
        NAServerInputCaps caps)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        RejectUnsupportedSolveOptions(parameters);

        var outputType = ParseOdOutputType(GetValue(parameters, "outputType"));

        var outSrid = ParseOutSr(parameters);
        var inSrid = ParseInSr(parameters, outSrid, "origins", "destinations");

        var origins = ParsePoints(GetValue(parameters, "origins"), "origins");
        if (origins.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one 'origins' point is required to solve an OD cost matrix.");
        }

        if (origins.Count > caps.MaxOrigins)
        {
            throw new NAServerParameterException(
                $"'origins' count {origins.Count} exceeds the maximum of {caps.MaxOrigins}.");
        }

        var destinations = ParsePoints(GetValue(parameters, "destinations"), "destinations");
        if (destinations.Count == 0)
        {
            throw new NAServerParameterException(
                "At least one 'destinations' point is required to solve an OD cost matrix.");
        }

        if (destinations.Count > caps.MaxDestinations)
        {
            throw new NAServerParameterException(
                $"'destinations' count {destinations.Count} exceeds the maximum of {caps.MaxDestinations}.");
        }

        var cutoff = ParseCutoff(parameters, "defaultCutoff", "cutoff");
        var destinationCount = ParsePositiveInt(
            GetValue(parameters, "defaultTargetDestinationCount"), "defaultTargetDestinationCount");
        if (destinationCount is > 0 && destinationCount > caps.MaxDestinations)
        {
            throw new NAServerParameterException(
                $"'defaultTargetDestinationCount' {destinationCount} exceeds the maximum of {caps.MaxDestinations}.");
        }

        EnsureSolvePairs(
            RoutingSolveBudget.MatrixPairCount(origins.Count, destinations.Count),
            caps,
            "OD cost matrix");
        var barriers = ParseBarriers(parameters, caps);
        var travelMode = ParseTravelMode(parameters);

        return new OdCostMatrixSolveRequest(origins, destinations, outSrid)
        {
            InSrid = inSrid,
            Cutoff = cutoff,
            DestinationCount = destinationCount,
            Barriers = barriers,
            TravelMode = travelMode,
            OutputType = outputType,
        };
    }

    private static double? ParseCutoff(IReadOnlyDictionary<string, string> parameters, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = GetValue(parameters, key);
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                || !double.IsFinite(parsed))
            {
                throw new NAServerParameterException($"'{key}' value '{value}' is not a valid finite number.");
            }

            return parsed > 0 ? parsed : null;
        }

        return null;
    }

    private static void EnsureSolvePairs(long pairCount, NAServerInputCaps caps, string operation)
    {
        try
        {
            RoutingSolveBudget.Ensure(pairCount, caps.MaxSolvePairs, operation);
        }
        catch (RoutingSolveBudgetExceededException ex)
        {
            throw new NAServerParameterException(ex.Message);
        }
    }

    private static int? ParsePositiveInt(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
        {
            throw new NAServerParameterException($"'{parameterName}' value '{value}' must be a positive integer.");
        }

        return parsed;
    }

    public static string? ParseTravelMode(IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var value = GetValue(parameters, "travelMode");
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed[0] != '{')
        {
            return trimmed;
        }

        // GSR travel-mode object: { "name": "Driving Time", "type": ... }. Use the
        // name as the mode token so SDK clients that POST the full object resolve to
        // the same advertised mode as a bare token.
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("name", out var name) &&
                name.ValueKind == JsonValueKind.String)
            {
                var resolved = name.GetString();
                return string.IsNullOrWhiteSpace(resolved) ? null : resolved.Trim();
            }
        }
        catch (JsonException)
        {
            throw new NAServerParameterException(
                "'travelMode' value is not a valid mode token or travel-mode object.");
        }

        throw new NAServerParameterException(
            "'travelMode' object did not contain a 'name'.");
    }
}
