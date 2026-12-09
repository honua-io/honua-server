// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;

namespace Honua.Core.Features.SensorThings.Domain;

public sealed record SensorThingsRelationship(string Target, bool Many);

public static class SensorThingsRelationships
{
    public const int MaxRelationshipDepth = 10;

    public static IReadOnlyList<string> EntitySets { get; } =
        ["Things", "Locations", "HistoricalLocations", "Datastreams", "Sensors", "ObservedProperties", "Observations", "FeaturesOfInterest"];

    private static readonly FrozenDictionary<string, SensorThingsRelationship> ThingsMap =
        new Dictionary<string, SensorThingsRelationship>
        {
            ["Locations"] = new("Locations", true),
            ["HistoricalLocations"] = new("HistoricalLocations", true),
            ["Datastreams"] = new("Datastreams", true)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, SensorThingsRelationship> LocationsMap =
        new Dictionary<string, SensorThingsRelationship>
        {
            ["Things"] = new("Things", true),
            ["HistoricalLocations"] = new("HistoricalLocations", true)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, SensorThingsRelationship> HistoricalLocationsMap =
        new Dictionary<string, SensorThingsRelationship>
        {
            ["Thing"] = new("Things", false),
            ["Locations"] = new("Locations", true)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, SensorThingsRelationship> DatastreamsMap =
        new Dictionary<string, SensorThingsRelationship>
        {
            ["Thing"] = new("Things", false),
            ["Sensor"] = new("Sensors", false),
            ["ObservedProperty"] = new("ObservedProperties", false),
            ["Observations"] = new("Observations", true)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, SensorThingsRelationship> DatastreamParentMap =
        new Dictionary<string, SensorThingsRelationship>
        {
            ["Datastreams"] = new("Datastreams", true)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, SensorThingsRelationship> ObservationsMap =
        new Dictionary<string, SensorThingsRelationship>
        {
            ["Datastream"] = new("Datastreams", false),
            ["FeatureOfInterest"] = new("FeaturesOfInterest", false)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, SensorThingsRelationship> FeaturesOfInterestMap =
        new Dictionary<string, SensorThingsRelationship>
        {
            ["Observations"] = new("Observations", true)
        }.ToFrozenDictionary();

    public static IReadOnlyDictionary<string, SensorThingsRelationship> For(string entitySet) => entitySet switch
    {
        "Things" => ThingsMap,
        "Locations" => LocationsMap,
        "HistoricalLocations" => HistoricalLocationsMap,
        "Datastreams" => DatastreamsMap,
        "Sensors" or "ObservedProperties" => DatastreamParentMap,
        "Observations" => ObservationsMap,
        "FeaturesOfInterest" => FeaturesOfInterestMap,
        _ => throw new ArgumentException("Unknown sensing entity set.", nameof(entitySet))
    };
}
