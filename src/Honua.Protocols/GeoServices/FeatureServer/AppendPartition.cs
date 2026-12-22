// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

// Positions map each add and update back to the feature's place in the submitted batch.
internal sealed record AppendPartition(GeoServicesFeature[] Adds, GeoServicesFeature[] Updates)
{
    public int[] AddPositions { get; init; } = [];

    public int[] UpdatePositions { get; init; } = [];

    public ImmutableArray<ExpectedAbsence> ExpectedAbsences { get; init; } = [];

    public static AppendPartition AddsOnly(GeoServicesFeature[] features)
        => new(features, []) { AddPositions = [.. Enumerable.Range(0, features.Length)] };
}

internal sealed record AppendUpsertMatches(IReadOnlyDictionary<string, long> ObjectIdByKey)
{
    public ImmutableArray<ExpectedAbsence> ExpectedAbsences { get; init; } = [];
}

internal sealed record AppendMatchField(string Name, MetadataV2FieldType Type = MetadataV2FieldType.String)
{
    public required string ObjectIdFieldName { get; init; }
}
