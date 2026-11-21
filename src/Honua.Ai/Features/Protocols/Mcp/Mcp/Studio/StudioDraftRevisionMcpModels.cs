// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Studio.Domain;

namespace Honua.Ai.Protocols.Mcp.Studio;

internal sealed class McpStudioListDraftRevisionsArgument
{
    [JsonPropertyName("draftId")]
    public Guid? DraftId { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("beforeGeneration")]
    public long? BeforeGeneration { get; set; }
}

internal sealed class McpStudioGetDraftRevisionArgument
{
    [JsonPropertyName("draftId")]
    public Guid? DraftId { get; set; }

    [JsonPropertyName("generation")]
    public long? Generation { get; set; }
}

internal sealed class McpStudioRestoreDraftRevisionArgument
{
    [JsonPropertyName("draftId")]
    public Guid? DraftId { get; set; }

    [JsonPropertyName("targetGeneration")]
    public long? TargetGeneration { get; set; }

    [JsonPropertyName("expectedGeneration")]
    public long? ExpectedGeneration { get; set; }

    [JsonPropertyName("idempotencyKey")]
    public string? IdempotencyKey { get; set; }
}

internal sealed record McpStudioDraftRevisionPage
{
    [JsonPropertyName("draftId")]
    public required Guid DraftId { get; init; }

    [JsonPropertyName("currentGeneration")]
    public required long CurrentGeneration { get; init; }

    [JsonPropertyName("revisions")]
    public required IReadOnlyList<StudioDraftRevisionSummary> Revisions { get; init; }

    [JsonPropertyName("nextBeforeGeneration")]
    public long? NextBeforeGeneration { get; init; }
}

internal sealed record McpStudioDraftRevisionOutput
{
    [JsonPropertyName("draftId")]
    public required Guid DraftId { get; init; }

    [JsonPropertyName("generation")]
    public required long Generation { get; init; }

    [JsonPropertyName("envelope")]
    public required StudioPackageEnvelope Envelope { get; init; }

    [JsonPropertyName("updatedBy")]
    public string? UpdatedBy { get; init; }

    [JsonPropertyName("updatedAt")]
    public required DateTimeOffset UpdatedAt { get; init; }
}
