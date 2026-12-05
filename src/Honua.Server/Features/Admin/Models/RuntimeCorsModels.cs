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

    // "configuration" until an administrator saves origins, "runtime" after.
    public required string Source { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

public sealed class UpdateCorsSettingsRequest
{
    public IReadOnlyList<string>? AllowedOrigins { get; init; }

    public bool AllowCredentials { get; init; }

    public int PreflightMaxAgeMinutes { get; init; } = 10;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(CorsSettingsResponse))]
[JsonSerializable(typeof(UpdateCorsSettingsRequest))]
[JsonSerializable(typeof(ApiResponse<CorsSettingsResponse>))]
[JsonSerializable(typeof(ApiResponse<object>))]
internal sealed partial class RuntimeCorsJsonContext : JsonSerializerContext;
