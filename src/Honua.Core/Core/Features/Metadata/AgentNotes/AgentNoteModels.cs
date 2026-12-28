// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Metadata.AgentNotes;

public static class AgentNoteConstants
{
    public const string Schema = "honua.agent-note/v1";

    public const string LayerKind = "layer";

    public const string OperationKind = "operation";

    public const string LiveSnapshotCatalogPath = "honua://metadata/v2/snapshot";

    public const string LiveProcessCatalogPath = "honua://geoprocessing/process-catalog";
}

public sealed record AgentNoteDocument
{
    [JsonPropertyName("schema")]
    public string Schema { get; init; } = AgentNoteConstants.Schema;

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("source_catalog")]
    public required AgentNoteSourceCatalog SourceCatalog { get; init; }

    [JsonPropertyName("declared_capabilities")]
    public required IReadOnlyList<string> DeclaredCapabilities { get; init; }

    [JsonPropertyName("stable_urls")]
    public required AgentNoteStableUrls StableUrls { get; init; }

    [JsonPropertyName("query_patterns")]
    public required IReadOnlyList<AgentNoteQueryPattern> QueryPatterns { get; init; }

    [JsonPropertyName("caveats")]
    public required IReadOnlyList<string> Caveats { get; init; }

    [JsonPropertyName("layer_details")]
    public AgentNoteLayerDetails? LayerDetails { get; init; }

    [JsonPropertyName("operation_details")]
    public AgentNoteOperationDetails? OperationDetails { get; init; }
}

public sealed record AgentNoteSourceCatalog
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

public sealed record AgentNoteStableUrls
{
    [JsonPropertyName("metadata")]
    public required string Metadata { get; init; }

    [JsonPropertyName("mcp_resource")]
    public required string McpResource { get; init; }
}

public sealed record AgentNoteQueryPattern
{
    [JsonPropertyName("protocol")]
    public required string Protocol { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("command")]
    public required string Command { get; init; }
}

public sealed record AgentNoteLayerDetails
{
    [JsonPropertyName("storage_srid")]
    public required int StorageSrid { get; init; }

    [JsonPropertyName("reprojection_policy")]
    public required string ReprojectionPolicy { get; init; }

    [JsonPropertyName("id_allocation")]
    public required string IdAllocation { get; init; }

    [JsonPropertyName("fields")]
    public required IReadOnlyList<AgentNoteField> Fields { get; init; }

    [JsonPropertyName("license")]
    public string? License { get; init; }

    [JsonPropertyName("attribution")]
    public string? Attribution { get; init; }
}

public sealed record AgentNoteField
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("nullable")]
    public required bool Nullable { get; init; }
}

public sealed record AgentNoteOperationDetails
{
    [JsonPropertyName("capability_key")]
    public required string CapabilityKey { get; init; }

    [JsonPropertyName("category")]
    public required string Category { get; init; }

    [JsonPropertyName("edition")]
    public required string Edition { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("maturity_implemented")]
    public required int MaturityImplemented { get; init; }

    [JsonPropertyName("maturity_experimental")]
    public required int MaturityExperimental { get; init; }

    [JsonPropertyName("entry_count")]
    public required int EntryCount { get; init; }
}

[JsonSerializable(typeof(AgentNoteDocument))]
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
public sealed partial class AgentNoteJsonContext : JsonSerializerContext;
