// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Mcp.Provenance;

public static class McpAnswerProvenanceConstants
{
    public const string Schema = "honua.mcp-answer-provenance/v1";

    public const string EvidenceReceiptSchema = "honua.certification-evidence-receipt/v2";

    public const string PropertyName = "answerProvenance";

    public const string DefaultFallbackSourceSha = "0000000000000000000000000000000000000000";

    public const string DefaultFallbackImageDigest =
        "sha256:0000000000000000000000000000000000000000000000000000000000000000";
}

public sealed record McpAnswerProvenanceEnvelope
{
    [JsonPropertyName("schema")]
    public string Schema { get; init; } = McpAnswerProvenanceConstants.Schema;

    [JsonPropertyName("candidate")]
    public required McpProvenanceCandidate Candidate { get; init; }

    [JsonPropertyName("layers")]
    public required IReadOnlyList<McpProvenanceLayerReference> Layers { get; init; }

    [JsonPropertyName("executed_requests")]
    public required IReadOnlyList<McpReplayableRequest> ExecutedRequests { get; init; }

    [JsonPropertyName("result_digest")]
    public required string ResultDigest { get; init; }

    [JsonPropertyName("receipt_id")]
    public required string ReceiptId { get; init; }

    [JsonPropertyName("evidence_receipt_schema")]
    public string? EvidenceReceiptSchema { get; init; }

    [JsonPropertyName("executed_at")]
    public required DateTimeOffset ExecutedAt { get; init; }

    [JsonPropertyName("geoprocessing")]
    public McpGeoprocessingProvenance? Geoprocessing { get; init; }

    [JsonPropertyName("legacy_provenance_uri")]
    public string? LegacyProvenanceUri { get; init; }
}

public sealed record McpProvenanceCandidate
{
    [JsonPropertyName("source_sha")]
    public required string SourceSha { get; init; }

    [JsonPropertyName("image_digest")]
    public required string ImageDigest { get; init; }

    [JsonPropertyName("candidate_cut_at")]
    public DateTimeOffset? CandidateCutAt { get; init; }
}

public sealed record McpProvenanceLayerReference
{
    [JsonPropertyName("layer_id")]
    public required string LayerId { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("resource_uri")]
    public string? ResourceUri { get; init; }

    [JsonPropertyName("source_revision")]
    public string? SourceRevision { get; init; }
}

public sealed record McpReplayableRequest
{
    [JsonPropertyName("protocol")]
    public required string Protocol { get; init; }

    [JsonPropertyName("method")]
    public required string Method { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("query_canonical")]
    public string? QueryCanonical { get; init; }

    [JsonPropertyName("query_canonical_sha256")]
    public string? QueryCanonicalSha256 { get; init; }

    [JsonPropertyName("body_sha256")]
    public string? BodySha256 { get; init; }

    [JsonPropertyName("response_sha256")]
    public required string ResponseSha256 { get; init; }

    [JsonPropertyName("partial_response")]
    public bool? PartialResponse { get; init; }
}

public sealed record McpGeoprocessingProvenance
{
    [JsonPropertyName("job_id")]
    public required string JobId { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("artifacts")]
    public required IReadOnlyList<McpGeoprocessingArtifactDigest> Artifacts { get; init; }
}

public sealed record McpGeoprocessingArtifactDigest
{
    [JsonPropertyName("artifact_id")]
    public required string ArtifactId { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    [JsonPropertyName("bytes")]
    public long? Bytes { get; init; }

    [JsonPropertyName("reference_sha256")]
    public string? ReferenceSha256 { get; init; }
}

public sealed record McpProvenanceReceiptView
{
    [JsonPropertyName("receiptId")]
    public required string ReceiptId { get; init; }

    [JsonPropertyName("toolName")]
    public required string ToolName { get; init; }

    [JsonPropertyName("candidateDigest")]
    public required string CandidateDigest { get; init; }

    [JsonPropertyName("resultDigest")]
    public required string ResultDigest { get; init; }

    [JsonPropertyName("rlsPolicyFingerprint")]
    public string? RlsPolicyFingerprint { get; init; }

    [JsonPropertyName("createdAt")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("expiresAt")]
    public required DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("provenance")]
    public required McpAnswerProvenanceEnvelope Provenance { get; init; }
}

[JsonSerializable(typeof(McpAnswerProvenanceEnvelope))]
[JsonSerializable(typeof(McpProvenanceReceiptView))]
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
public sealed partial class McpProvenanceJsonContext : JsonSerializerContext;
