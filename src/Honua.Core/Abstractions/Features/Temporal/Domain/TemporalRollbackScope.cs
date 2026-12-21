// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Features.Temporal.Domain;

// Changes after FromGeneration, up to and including ToGeneration.
public sealed record TemporalGenerationWindow(int StorageLayerId, long FromGeneration, long ToGeneration);

// Counts of the features whose state differs between the two ends of a window.
public sealed record TemporalRollbackScope
{
    public static TemporalRollbackScope Empty { get; } = new();

    public int DifferingFeatures { get; init; }

    // Existed at the start of the window and deleted since.
    public int DeletedFeatures { get; init; }

    // Existed at the start of the window, in a state the change log did not keep.
    public int FeaturesWithoutImage { get; init; }

    public static TemporalRollbackScope Of(IReadOnlyCollection<TemporalRollbackFeature> features)
        => new()
        {
            DifferingFeatures = features.Count,
            DeletedFeatures = features.Count(static feature => feature.ExistedAtCheckpoint && !feature.ExistsNow),
            FeaturesWithoutImage = features.Count(static feature => feature.ExistedAtCheckpoint && feature.Attributes is null)
        };
}

// One feature whose state differs between the two ends of a window. Attributes and Geometry hold its state at the start.
public sealed record TemporalRollbackFeature
{
    public required long ObjectId { get; init; }

    public required bool ExistedAtCheckpoint { get; init; }

    public required bool ExistsNow { get; init; }

    public JsonElement? Attributes { get; init; }

    public byte[]? Geometry { get; init; }

    public bool GeometryDiffers { get; init; }
}
