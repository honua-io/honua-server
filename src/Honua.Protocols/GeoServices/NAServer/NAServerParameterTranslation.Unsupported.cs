// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Protocols.GeoServices.NAServer;

internal static partial class NAServerParameterTranslation
{
    // Solves always minimise travel time over stops in input order without time windows,
    // so a request for another impedance, a reordered sequence or time windows would get
    // an answer to a different question.
    private static void RejectUnsupportedSolveOptions(IReadOnlyDictionary<string, string> parameters)
    {
        var impedance = GetValue(parameters, "impedanceAttributeName");
        if (!string.IsNullOrWhiteSpace(impedance) &&
            !impedance.Trim().Equals(NAServerMetadata.TimeAttributeName, StringComparison.OrdinalIgnoreCase))
        {
            throw new NAServerParameterException(
                $"'impedanceAttributeName' value '{impedance}' is not supported; solves use the " +
                $"{NAServerMetadata.TimeAttributeName} impedance, reported in minutes.");
        }

        RejectEnabledOption(parameters, "findBestSequence", "stops are visited in input order");
        RejectEnabledOption(parameters, "useTimeWindows", "time windows are not applied");
    }

    private static void RejectEnabledOption(
        IReadOnlyDictionary<string, string> parameters,
        string parameterName,
        string unsupportedReason)
    {
        var value = GetValue(parameters, parameterName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (!bool.TryParse(value.Trim(), out var enabled) || enabled)
        {
            throw new NAServerParameterException(
                $"'{parameterName}' value '{value}' is not supported; only false is accepted because {unsupportedReason}.");
        }
    }

    private static void RejectBarrierCostAttributes(JsonElement feature, string parameterName)
    {
        if (!feature.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var attribute in attributes.EnumerateObject())
        {
            if (attribute.Value.ValueKind == JsonValueKind.Null ||
                !RoutingBarrierCostAttributes.IsCostAttribute(attribute.Name))
            {
                continue;
            }

            if (ReadFiniteNumber(attribute.Value) is not { } value)
            {
                throw new NAServerParameterException(
                    $"'{parameterName}' attribute '{attribute.Name}' must be a finite number.");
            }

            if (RoutingBarrierCostAttributes.Validate(attribute.Name, value) is { } error)
            {
                throw new NAServerParameterException($"'{parameterName}': {error}");
            }
        }
    }

    private static double? ReadFiniteNumber(JsonElement value)
    {
        double? number = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var parsed) => parsed,
            JsonValueKind.String when double.TryParse(
                value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var text) => text,
            _ => null,
        };
        return number is { } finite && double.IsFinite(finite) ? finite : null;
    }
}
