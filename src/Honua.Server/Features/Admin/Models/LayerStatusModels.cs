// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

internal sealed record LayerStatusUpdateRequest
{
    public string? Lifecycle { get; init; }
    public string? State { get; init; }
}

internal sealed record LayerStatusResponse
{
    public int StorageLayerId { get; init; }
    public MetadataV2LifecycleStatus Lifecycle { get; init; }
    public MetadataV2OperationalState State { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LayerStatusUpdateRequest))]
[JsonSerializable(typeof(ApiResponse<LayerStatusResponse>))]
internal sealed partial class LayerStatusJsonContext : JsonSerializerContext;
