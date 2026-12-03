// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices.NAServer;

internal sealed record NAServerLengthUnit(string EsriName, double MetersPerUnit)
{
    public static readonly NAServerLengthUnit Meters = new("esriNAUMeters", 1);
    public static readonly NAServerLengthUnit Kilometers = new("esriNAUKilometers", 1_000);
    public static readonly NAServerLengthUnit Feet = new("esriNAUFeet", 0.3048);
    public static readonly NAServerLengthUnit Yards = new("esriNAUYards", 0.9144);
    public static readonly NAServerLengthUnit Miles = new("esriNAUMiles", 1_609.344);
    public static readonly NAServerLengthUnit NauticalMiles = new("esriNAUNauticalMiles", 1_852);

    // The unit of the network distance attribute: route Total_Length and OD Total_Distance are reported in it.
    public static readonly NAServerLengthUnit NetworkDistance = Kilometers;

    public static readonly NAServerLengthUnit DefaultDirections = Kilometers;

    public static IReadOnlyList<NAServerLengthUnit> Supported { get; } =
        [Meters, Kilometers, Feet, Yards, Miles, NauticalMiles];

    public double FromMeters(double meters) => meters / MetersPerUnit;
}
