// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Geoprocessing.Domain;

public enum ProcessStreamingMode
{
    Streaming,

    BoundedMaterialization,

    NonVector
}

public sealed record ProcessStreamingContract
{
    public required ProcessStreamingMode Mode { get; init; }

    public int? MaxMaterializedFeatures { get; init; }

    public long? MaxMaterializedBytes { get; init; }

    public string? MaterializationReason { get; init; }

    public static ProcessStreamingContract Streaming { get; } = new()
    {
        Mode = ProcessStreamingMode.Streaming
    };

    public static ProcessStreamingContract NonVector { get; } = new()
    {
        Mode = ProcessStreamingMode.NonVector
    };

    public static ProcessStreamingContract Bounded(int maxFeatures, long maxBytes, string reason)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFeatures);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        return new ProcessStreamingContract
        {
            Mode = ProcessStreamingMode.BoundedMaterialization,
            MaxMaterializedFeatures = maxFeatures,
            MaxMaterializedBytes = maxBytes,
            MaterializationReason = reason
        };
    }
}
