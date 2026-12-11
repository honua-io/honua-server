// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin.Models;

/// <summary>Runtime server settings as the settings API reports them; the basemap token is never returned.</summary>
public sealed class ServerSettingsResponse
{
    /// <summary>Whether anonymous visitors can read the public catalog of open-data Datasets.</summary>
    public bool PublicCatalogEnabled { get; init; }

    /// <summary>The maximum record count a query returns.</summary>
    public int DefaultMaxRecordCount { get; init; }

    /// <summary>The configured ceiling the record count cannot exceed.</summary>
    public int MaxRecordCountLimit { get; init; }

    /// <summary>The default basemap URL for Maps, when one is set.</summary>
    public string? DefaultBasemapUrl { get; init; }

    /// <summary>Whether a basemap provider token is stored.</summary>
    public bool BasemapTokenConfigured { get; init; }

    /// <summary>"configuration" until an administrator saves settings, "runtime" after, or "unreadable" when the stored settings cannot be read; saving replaces them.</summary>
    public required string Source { get; init; }

    /// <summary>When the settings were last saved.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Who last saved the settings.</summary>
    public string? UpdatedBy { get; init; }
}

/// <summary>Changes the runtime server settings. A field left out keeps its stored value; an empty basemap URL or token removes it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UpdateServerSettingsRequest
{
    /// <summary>Whether anonymous visitors can read the public catalog.</summary>
    public bool? PublicCatalogEnabled { get; init; }

    /// <summary>The maximum record count a query returns, from 1 to the configured maximum.</summary>
    public int? DefaultMaxRecordCount { get; init; }

    /// <summary>True returns the record count to the configured maximum; cannot be sent with a record count.</summary>
    public bool? ResetDefaultMaxRecordCount { get; init; }

    /// <summary>An absolute HTTPS basemap URL template with {z}, {x}, {y} and optionally {token}; empty removes it.</summary>
    public string? DefaultBasemapUrl { get; init; }

    /// <summary>A new basemap provider token; empty removes the stored token.</summary>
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
