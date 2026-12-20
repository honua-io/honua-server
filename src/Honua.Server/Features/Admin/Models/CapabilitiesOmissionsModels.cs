// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

public sealed record CapabilitiesOmissionsResponse
{
    [JsonPropertyName("omissions")]
    public IReadOnlyList<CapabilitiesOmissionItem> Omissions { get; init; } = [];

    [JsonPropertyName("generatedAt")]
    public DateTimeOffset GeneratedAt { get; init; }

    [JsonPropertyName("ttlSeconds")]
    public int TtlSeconds { get; init; }

    [JsonPropertyName("maxEntries")]
    public int MaxEntries { get; init; }
}

public sealed record CapabilitiesOmissionItem
{
    [JsonPropertyName("resourceId")]
    public required string ResourceId { get; init; }

    [JsonPropertyName("protocol")]
    public required string Protocol { get; init; }

    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    [JsonPropertyName("errorClass")]
    public required string ErrorClass { get; init; }

    [JsonPropertyName("observedAt")]
    public required DateTimeOffset ObservedAt { get; init; }

    [JsonPropertyName("expiresAt")]
    public required DateTimeOffset ExpiresAt { get; init; }
}

[JsonSerializable(typeof(ApiResponse<CapabilitiesOmissionsResponse>))]
internal sealed partial class CapabilitiesOmissionsJsonContext : JsonSerializerContext
{
}
