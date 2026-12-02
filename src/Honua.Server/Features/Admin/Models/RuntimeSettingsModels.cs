// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

public sealed class CorsSettingsResponse
{
    public required IReadOnlyList<string> AllowedOrigins { get; init; }

    public bool AllowCredentials { get; init; }

    public int PreflightMaxAgeMinutes { get; init; }

    public required string Source { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

public sealed class UpdateCorsSettingsRequest
{
    public required IReadOnlyList<string> AllowedOrigins { get; init; }

    public bool? AllowCredentials { get; init; }

    public int? PreflightMaxAgeMinutes { get; init; }
}

public sealed class RuntimeServerSettingsResponse
{
    public bool PublicCatalogEnabled { get; init; }

    public int DefaultMaxRecordCount { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    public string? MapboxToken { get; init; }

    public bool HasMapboxToken { get; init; }

    public required string Source { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

public sealed class UpdateRuntimeServerSettingsRequest
{
    public bool? PublicCatalogEnabled { get; init; }

    public int? DefaultMaxRecordCount { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    public string? MapboxToken { get; init; }

    public bool ClearMapboxToken { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(CorsSettingsResponse))]
[JsonSerializable(typeof(UpdateCorsSettingsRequest))]
[JsonSerializable(typeof(ApiResponse<CorsSettingsResponse>))]
[JsonSerializable(typeof(RuntimeServerSettingsResponse))]
[JsonSerializable(typeof(UpdateRuntimeServerSettingsRequest))]
[JsonSerializable(typeof(ApiResponse<RuntimeServerSettingsResponse>))]
[JsonSerializable(typeof(ApiResponse<object>))]
internal sealed partial class RuntimeSettingsJsonContext : JsonSerializerContext;
