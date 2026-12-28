// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Server.Features.Protocols.Zarr.Models;

internal sealed record ZarrTilePlanResponse
{
    [JsonPropertyName("schema")]
    public string Schema { get; init; } = ZarrTilePlanConstants.SchemaId;

    [JsonPropertyName("request")]
    public required ZarrPlanRequestDescriptor Request { get; init; }

    [JsonPropertyName("store_selection")]
    public required ZarrPlanStoreSelection StoreSelection { get; init; }

    [JsonPropertyName("decision")]
    public required ZarrPlanDecision Decision { get; init; }

    [JsonPropertyName("reads")]
    public required ZarrPlanArrayRead[] Reads { get; init; }

    [JsonPropertyName("totals")]
    public required ZarrPlanTotals Totals { get; init; }
}

internal sealed record ZarrPlanRequestDescriptor
{
    [JsonPropertyName("layer_id")]
    public required string LayerId { get; init; }

    [JsonPropertyName("request_kind")]
    public required string RequestKind { get; init; }

    [JsonPropertyName("tile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZarrPlanTileTarget? Tile { get; init; }

    [JsonPropertyName("window")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZarrPlanWindowTarget? Window { get; init; }

    [JsonPropertyName("variable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Variable { get; init; }

    [JsonPropertyName("datetime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Datetime { get; init; }

    [JsonPropertyName("elevation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Elevation { get; init; }

    [JsonPropertyName("render_spec_hash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RenderSpecHash { get; init; }
}

internal sealed record ZarrPlanTileTarget
{
    [JsonPropertyName("tile_matrix_set_id")]
    public required string TileMatrixSetId { get; init; }

    [JsonPropertyName("z")]
    public required int Z { get; init; }

    [JsonPropertyName("x")]
    public required int X { get; init; }

    [JsonPropertyName("y")]
    public required int Y { get; init; }
}

internal sealed record ZarrPlanWindowTarget
{
    [JsonPropertyName("bbox")]
    public required double[] Bbox { get; init; }

    [JsonPropertyName("crs")]
    public required string Crs { get; init; }
}

internal sealed record ZarrPlanStoreSelection
{
    [JsonPropertyName("store_id")]
    public string? StoreId { get; init; }

    [JsonPropertyName("zarr_format")]
    public string? ZarrFormat { get; init; }

    [JsonPropertyName("selection_reason")]
    public required string SelectionReason { get; init; }

    [JsonPropertyName("candidate_store_ids")]
    public required string[] CandidateStoreIds { get; init; }
}

internal sealed record ZarrPlanDecision
{
    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("refusal_reasons")]
    public required ZarrPlanRefusalReason[] RefusalReasons { get; init; }
}

internal sealed record ZarrPlanRefusalReason
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }
}

internal sealed record ZarrPlanArrayRead
{
    [JsonPropertyName("array_name")]
    public required string ArrayName { get; init; }

    [JsonPropertyName("dtype")]
    public required string Dtype { get; init; }

    [JsonPropertyName("chunk_shape")]
    public required int[] ChunkShape { get; init; }

    [JsonPropertyName("chunk_ranges")]
    public required ZarrPlanChunkRange[] ChunkRanges { get; init; }

    [JsonPropertyName("chunk_count")]
    public required long ChunkCount { get; init; }

    [JsonPropertyName("estimated_decoded_bytes")]
    public required long EstimatedDecodedBytes { get; init; }

    [JsonPropertyName("estimated_compressed_bytes")]
    public required long EstimatedCompressedBytes { get; init; }
}

internal sealed record ZarrPlanChunkRange
{
    [JsonPropertyName("axis")]
    public required string Axis { get; init; }

    [JsonPropertyName("start")]
    public required int Start { get; init; }

    [JsonPropertyName("stop")]
    public required int Stop { get; init; }
}

internal sealed record ZarrPlanTotals
{
    [JsonPropertyName("chunk_count")]
    public required long ChunkCount { get; init; }

    [JsonPropertyName("estimated_decoded_bytes")]
    public required long EstimatedDecodedBytes { get; init; }

    [JsonPropertyName("estimated_compressed_bytes")]
    public required long EstimatedCompressedBytes { get; init; }

    [JsonPropertyName("estimated_output_bytes")]
    public required long EstimatedOutputBytes { get; init; }

    [JsonPropertyName("max_chunks")]
    public int MaxChunks { get; init; } = ZarrTilePlanConstants.MaxChunks;

    [JsonPropertyName("max_decoded_bytes")]
    public long MaxDecodedBytes { get; init; } = ZarrTilePlanConstants.MaxDecodedBytes;

    [JsonPropertyName("max_compressed_bytes")]
    public long MaxCompressedBytes { get; init; } = ZarrTilePlanConstants.MaxCompressedBytes;

    [JsonPropertyName("max_concurrent_reads")]
    public int MaxConcurrentReads { get; init; } = ZarrTilePlanConstants.MaxConcurrentReads;
}

internal static class ZarrTilePlanConstants
{
    public const string SchemaId = "honua.zarr-tile-plan-explain/v1";
    public const string StoreIdHeader = "X-Honua-Zarr-Store-Id";
    public const int MaxChunks = 4096;
    public const long MaxDecodedBytes = 268_435_456;
    public const long MaxCompressedBytes = 269_484_032;
    public const int MaxConcurrentReads = 8;
}
