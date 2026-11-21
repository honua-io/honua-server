// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

public sealed record DiscoveryMetadataUpdateRequest
{
    public required string Etag { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string[] Keywords { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement>? CustomFields { get; init; }
}

public sealed record DiscoveryMetadataResponse
{
    public required string Etag { get; init; }
    public required string EntityId { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Keywords { get; init; } = [];
    public IReadOnlyList<DiscoveryPublicationImpact> AffectedPublications { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> CustomFields { get; init; } = new Dictionary<string, JsonElement>();
    public IReadOnlyList<MetadataV2CustomFieldDefinition> CustomFieldSchema { get; init; } = [];
}

public sealed record DiscoveryPublicationImpact(string PublicationId, string ServiceName, string Identifier)
{
    public int? PreviewStorageLayerId { get; init; }
}

public sealed record MetadataFieldHistoryItemResponse
{
    public required long Id { get; init; }
    public required long Revision { get; init; }
    public required string ItemKind { get; init; }
    public required string ItemId { get; init; }
    public required IReadOnlyList<string> FieldPath { get; init; }
    public JsonElement? OldValue { get; init; }
    public JsonElement? NewValue { get; init; }
    public required string Actor { get; init; }
    public required DateTimeOffset ChangedAt { get; init; }
}

public sealed record MetadataFieldHistoryResponse
{
    public required string EntityId { get; init; }
    public required string ItemKind { get; init; }
    public required IReadOnlyList<MetadataFieldHistoryItemResponse> Entries { get; init; }
}

public sealed record MetadataCustomFieldSchemasResponse
{
    public required string Etag { get; init; }
    public required IReadOnlyList<MetadataV2CustomFieldDefinition> Fields { get; init; }
}

public sealed record UpdateMetadataCustomFieldSchemasRequest
{
    public required string Etag { get; init; }
    public IReadOnlyList<MetadataV2CustomFieldDefinition> Fields { get; init; } = [];
}

public sealed record MetadataProposalAcceptedResponse
{
    public required string ProposalId { get; init; }
    public required string OperationId { get; init; }
    public required string Status { get; init; }
    public string? Message { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DiscoveryMetadataUpdateRequest))]
[JsonSerializable(typeof(ApiResponse<DiscoveryMetadataResponse>))]
[JsonSerializable(typeof(ApiResponse<MetadataFieldHistoryResponse>))]
[JsonSerializable(typeof(ApiResponse<MetadataCustomFieldSchemasResponse>))]
[JsonSerializable(typeof(UpdateMetadataCustomFieldSchemasRequest))]
[JsonSerializable(typeof(ApiResponse<MetadataProposalAcceptedResponse>))]
public sealed partial class DiscoveryMetadataJsonContext : JsonSerializerContext;
