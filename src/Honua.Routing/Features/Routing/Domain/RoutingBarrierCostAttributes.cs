// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Routing.Features.Routing.Domain;

// Barriers only close edges. A barrier that asks for an added or scaled cost is rejected,
// because treating it as a closure would return a different route without saying so.
public static class RoutingBarrierCostAttributes
{
    private const string BarrierTypeName = "BarrierType";
    private const string CostAdjustmentPrefix = "Attr_";
    private const string TravelTimeScaleName = "Attr_TravelTime";
    private const double RestrictionBarrierType = 0;
    private const double NoAddedCost = 0;
    private const double UnscaledTravelTime = 1;

    public static bool IsCostAttribute(string attributeName)
        => attributeName.Equals(BarrierTypeName, StringComparison.OrdinalIgnoreCase)
           || attributeName.StartsWith(CostAdjustmentPrefix, StringComparison.OrdinalIgnoreCase);

    public static string? Validate(string attributeName, double value)
    {
        if (attributeName.Equals(BarrierTypeName, StringComparison.OrdinalIgnoreCase))
        {
            return value.CompareTo(RestrictionBarrierType) == 0
                ? null
                : "Only restriction barriers (BarrierType 0) are supported; added-cost and scaled-cost barriers are not.";
        }

        if (!attributeName.StartsWith(CostAdjustmentPrefix, StringComparison.OrdinalIgnoreCase)
            || value.CompareTo(NoAddedCost) == 0
            || (attributeName.Equals(TravelTimeScaleName, StringComparison.OrdinalIgnoreCase) && value.CompareTo(UnscaledTravelTime) == 0))
        {
            return null;
        }

        return $"Barrier cost adjustment '{attributeName}' is not supported; barriers only close the edges they touch.";
    }
}
