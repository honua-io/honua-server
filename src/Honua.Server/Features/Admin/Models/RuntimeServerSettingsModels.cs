// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

public sealed class ServerSettingsResponse
{
    public bool PublicCatalogEnabled { get; init; }

    public int DefaultMaxRecordCount { get; init; }

    public int MaxRecordCountLimit { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    public bool BasemapTokenConfigured { get; init; }

    // "configuration", "runtime" or "unreadable".
    public required string Source { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

// An omitted field keeps its stored value; an empty basemap URL or token removes it.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UpdateServerSettingsRequest
{
    public bool? PublicCatalogEnabled { get; init; }

    public int? DefaultMaxRecordCount { get; init; }

    public bool? ResetDefaultMaxRecordCount { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    public string? BasemapToken { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ServerSettingsResponse))]
[JsonSerializable(typeof(UpdateServerSettingsRequest))]
[JsonSerializable(typeof(ApiResponse<ServerSettingsResponse>))]
[JsonSerializable(typeof(ApiResponse<object>))]
internal sealed partial class RuntimeServerSettingsJsonContext : JsonSerializerContext;
