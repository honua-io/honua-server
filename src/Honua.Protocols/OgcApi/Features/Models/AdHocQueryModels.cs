// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Protocols.Ogc.Api.Features.Models;

// The single-query form of the query expression in OGC API - Features - Part 10 (draft 26-008).
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AdHocQueryRequest
{
    public string? Title { get; init; }

    public string? Description { get; init; }

    public string[]? Collections { get; init; }

    public JsonElement? Filter { get; init; }

    [JsonPropertyName("filter-lang")]
    public string? FilterLang { get; init; }

    [JsonPropertyName("filter-crs")]
    public string? FilterCrs { get; init; }

    public string[]? Properties { get; init; }

    public string[]? Sortby { get; init; }

    public int? Limit { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AdHocQueryRequest))]
internal sealed partial class AdHocQueryJsonContext : JsonSerializerContext
{
}
