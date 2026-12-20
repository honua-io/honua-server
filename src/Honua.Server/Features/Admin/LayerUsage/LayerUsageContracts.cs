// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Server.Features.Admin.LayerUsage;

public sealed class LayerUsageOptions
{
    public const string SectionName = "Observability:LayerUsage";

    public bool Enabled { get; set; }

    public double SampleRate { get; set; } = 0.01;

    public int RetentionDays { get; set; } = 30;

    public int MaxEntries { get; set; } = 10_000;
}

public sealed record LayerUsageRecord
{
    public required DateTimeOffset Timestamp { get; init; }

    public required string Protocol { get; init; }

    public required string Operation { get; init; }

    public string? Service { get; init; }

    public required IReadOnlyList<string> LayerIds { get; init; }

    public required string CallerId { get; init; }

    public required int StatusCode { get; init; }

    public required long Bytes { get; init; }

    public required double DurationMs { get; init; }

    public string? Bbox { get; init; }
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

public sealed record LayerUsageRollupResponse
{
    public DateTimeOffset? Since { get; init; }

    public required int RetentionDays { get; init; }

    public required long TotalSampledRequests { get; init; }

    public required IReadOnlyList<LayerUsageRollupEntry> Layers { get; init; }
}

public interface ILayerUsageStore
{
    void Record(LayerUsageRecord record);

    int PruneExpired(DateTimeOffset now);

    LayerUsageRollupResponse GetRollup(DateTimeOffset? since = null);

    IReadOnlyList<LayerUsageRecord> ListSince(DateTimeOffset? since = null);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(LayerUsageRecord))]
[JsonSerializable(typeof(LayerUsageRollupEntry))]
[JsonSerializable(typeof(LayerUsageRollupResponse))]
[JsonSerializable(typeof(IReadOnlyList<LayerUsageRollupEntry>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
internal sealed partial class LayerUsageJsonContext : JsonSerializerContext
{
}
