// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Core.Features.Observability.Domain;

public sealed record LayerUsageRecord
{
    // Set once by the caller's process, so storing a batch again after an unclear commit adds nothing.
    public Guid SampleId { get; init; } = Guid.CreateVersion7();

    public required DateTimeOffset Timestamp { get; init; }

    public required string Protocol { get; init; }

    public required string Operation { get; init; }

    public string? Service { get; init; }

    public required IReadOnlyList<string> LayerIds { get; init; }

    public required string CallerId { get; init; }

    [JsonConverter(typeof(JsonStringEnumConverter<AuditActorType>))]
    public AuditActorType CallerType { get; init; }

    public required int StatusCode { get; init; }

    public required long Bytes { get; init; }

    public required double DurationMs { get; init; }

    public string? Bbox { get; init; }

    [JsonIgnore]
    public bool IsError => StatusCode >= 400;
}

public sealed record LayerUsageRollupEntry
{
    public string? Service { get; init; }

    public required string LayerId { get; init; }

    public required long RequestCount { get; init; }

    public required long ErrorCount { get; init; }

    public required long TotalBytes { get; init; }

    public required double TotalDurationMs { get; init; }

    public required DateTimeOffset LastSeenAt { get; init; }
}

public sealed record LayerUsageRollup
{
    // One rollup never lists more layers than this; LayersTruncated says when some were left out.
    public const int MaxLayers = 10_000;

    public required long TotalSampledRequests { get; init; }

    public DateTimeOffset? OldestSampleAt { get; init; }

    public required IReadOnlyList<LayerUsageRollupEntry> Layers { get; init; }

    public required bool LayersTruncated { get; init; }
}

// Both ends are inclusive.
public readonly record struct LayerUsageWindow(DateTimeOffset Since, DateTimeOffset Until);

public readonly record struct LayerUsageRetention(DateTimeOffset KeepSince, int MaxRows);
