// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Server.Features.Admin.LayerUsage;

public sealed class LayerUsageOptions
{
    public const string SectionName = "Observability:LayerUsage";

    private const int MaxRetentionDays = 3_650;

    public bool Enabled { get; set; }

    public double SampleRate { get; set; } = 0.01;

    public int RetentionDays { get; set; } = 30;

    public int MaxStoredRows { get; set; } = 1_000_000;

    public bool ExportToAuditSinks { get; set; }

    internal int EffectiveRetentionDays => Math.Clamp(RetentionDays, 1, MaxRetentionDays);

    // A live settings edit below 1 is a mistake, not a request to delete the history.
    internal int EffectiveMaxStoredRows => MaxStoredRows >= 1 ? MaxStoredRows : int.MaxValue;

    internal DateTimeOffset KeepSince(DateTimeOffset now) => now - TimeSpan.FromDays(EffectiveRetentionDays);
}

public sealed record LayerUsageRollupResponse
{
    public DateTimeOffset? Since { get; init; }

    public required int RetentionDays { get; init; }

    // Null when nothing was sampled. Usage before this moment, and use no sample caught, is unknown, not zero.
    public DateTimeOffset? OldestSampleAt { get; init; }

    public required long TotalSampledRequests { get; init; }

    public required IReadOnlyList<LayerUsageRollupEntry> Layers { get; init; }

    public required bool LayersTruncated { get; init; }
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
