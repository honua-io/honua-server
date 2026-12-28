// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Infrastructure.Models;

namespace Honua.Ai.AnalysisContent;

internal sealed record CreateAnalysisContentItemRequest
{
    public AnalysisContentKind Kind { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Title { get; init; }

    public SavedQueryContent? SavedQuery { get; init; }

    public AnalysisPackageContent? AnalysisPackage { get; init; }
}

internal sealed record CreateAnalysisContentVersionRequest
{
    public SavedQueryContent? SavedQuery { get; init; }

    public AnalysisPackageContent? AnalysisPackage { get; init; }

    public string? BasedOnVersionId { get; init; }

    public string? CreatedFromJobId { get; init; }

    public IReadOnlyList<string>? CreatedFromArtifactIds { get; init; }
}

internal sealed record PreviewSavedQueryRequest
{
    public int? Limit { get; init; }
}

internal sealed record RunAnalysisContentVersionRequest
{
    public string? IdempotencyKey { get; init; }

    public IReadOnlyDictionary<string, string>? Parameters { get; init; }
}

internal sealed record RerunAnalysisContentVersionRequest
{
    public string? IdempotencyKey { get; init; }

    public string? RerunOfJobId { get; init; }

    public string? RerunOfResultPackageId { get; init; }

    public IReadOnlyDictionary<string, string>? ParameterOverrides { get; init; }
}

internal sealed record AnalysisContentItemResponse
{
    public required AnalysisContentItem Item { get; init; }

    public required AnalysisContentVersion Version { get; init; }
}

internal sealed record AnalysisContentItemListResponse
{
    public IReadOnlyList<AnalysisContentItem> Items { get; init; } = [];

    public required long TotalCount { get; init; }

    public required int Limit { get; init; }

    public required int Offset { get; init; }
}

internal sealed record AnalysisContentEstimateResponse
{
    public required string ItemId { get; init; }

    public required int Version { get; init; }

    public required string VersionId { get; init; }

    public required AnalysisContentEstimate Estimate { get; init; }
}

internal sealed record AnalysisContentVersionResponse
{
    public required AnalysisContentItem Item { get; init; }

    public required AnalysisContentVersion Version { get; init; }
}

internal sealed record AnalysisContentJobResponse
{
    public required string JobId { get; init; }

    public required ExecutionJobStatus Status { get; init; }

    public required AnalysisContentVersion Version { get; init; }
}

internal sealed record AnalysisArtifactResponse
{
    public required ResultArtifactRecord Artifact { get; init; }

    public required ArtifactBindingRef Binding { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CreateAnalysisContentItemRequest))]
[JsonSerializable(typeof(CreateAnalysisContentVersionRequest))]
[JsonSerializable(typeof(PreviewSavedQueryRequest))]
[JsonSerializable(typeof(RunAnalysisContentVersionRequest))]
[JsonSerializable(typeof(RerunAnalysisContentVersionRequest))]
[JsonSerializable(typeof(AnalysisContentItemResponse))]
[JsonSerializable(typeof(AnalysisContentItemListResponse))]
[JsonSerializable(typeof(AnalysisContentEstimateResponse))]
[JsonSerializable(typeof(AnalysisContentVersionResponse))]
[JsonSerializable(typeof(AnalysisContentJobResponse))]
[JsonSerializable(typeof(AnalysisArtifactResponse))]
[JsonSerializable(typeof(SavedQueryPreviewResult))]
[JsonSerializable(typeof(AnalysisJobLogs))]
[JsonSerializable(typeof(AnalysisJobFailure))]
[JsonSerializable(typeof(ProblemDetailsResponse))]
[JsonSerializable(typeof(AnalysisContentItem))]
[JsonSerializable(typeof(AnalysisContentVersion))]
[JsonSerializable(typeof(AnalysisContentEstimate))]
[JsonSerializable(typeof(AnalysisContentLayerEstimate))]
[JsonSerializable(typeof(SavedQueryContent))]
[JsonSerializable(typeof(AnalysisPackageContent))]
[JsonSerializable(typeof(ResultArtifactRecord))]
[JsonSerializable(typeof(ArtifactBindingRef))]
[JsonSerializable(typeof(AnalysisPlan))]
[JsonSerializable(typeof(AnalysisPlanStep))]
[JsonSerializable(typeof(RasterSourceDescriptor))]
[JsonSerializable(typeof(PostgisRasterSourceDescriptor))]
[JsonSerializable(typeof(ObjectStoreCogRasterSourceDescriptor))]
[JsonSerializable(typeof(RasterSourcePixelScale))]
[JsonSerializable(typeof(ObjectStoreZarrRasterSourceDescriptor))]
[JsonSerializable(typeof(StagedArtifactRasterSourceDescriptor))]
[JsonSerializable(typeof(InlineRasterSourceDescriptor))]
[JsonSerializable(typeof(Dictionary<string, RasterSourceDescriptor>))]
[JsonSerializable(typeof(AnalysisIntent))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
internal sealed partial class AnalysisContentApiJsonContext : JsonSerializerContext
{
}
