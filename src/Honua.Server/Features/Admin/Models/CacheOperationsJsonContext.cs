// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ApiResponse<CacheHealthResponse>))]
[JsonSerializable(typeof(ApiResponse<CacheStatisticsResponse>))]
[JsonSerializable(typeof(ApiResponse<CacheOperationsInvalidationResponse>))]
[JsonSerializable(typeof(ApiResponse<CacheWarmingStatusResponse>))]
[JsonSerializable(typeof(ApiResponse<CacheWarmingRunResponse>))]
[JsonSerializable(typeof(CacheHealthResponse))]
[JsonSerializable(typeof(CacheStatisticsResponse))]
[JsonSerializable(typeof(CacheTypeStatisticsResponse))]
[JsonSerializable(typeof(CacheOperationsInvalidationRequest))]
[JsonSerializable(typeof(CacheOperationsInvalidationResponse))]
[JsonSerializable(typeof(CacheWarmingTriggerRequest))]
[JsonSerializable(typeof(CacheWarmingStatusResponse))]
[JsonSerializable(typeof(CacheWarmingRunResponse))]
[JsonSerializable(typeof(CacheWarmingHotTileResponse))]
internal sealed partial class CacheOperationsJsonContext : JsonSerializerContext
{
}
