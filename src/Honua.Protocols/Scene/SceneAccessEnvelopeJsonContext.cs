// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Protocols.Scene.Models;

namespace Honua.Protocols.Scene;

internal sealed class SceneAccessTokenPayload
{
    [JsonPropertyName("s")]
    public string SceneId { get; init; } = string.Empty;

    [JsonPropertyName("e")]
    public long ExpiresAtUnixSeconds { get; init; }

    [JsonPropertyName("p")]
    public string? PolicyFingerprint { get; init; }

    [JsonPropertyName("k")]
    public string? KeyId { get; init; }

    [JsonPropertyName("u")]
    public string? PrincipalFingerprint { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(SceneAccessEnvelope))]
[JsonSerializable(typeof(SceneAccessCredentialTransport))]
[JsonSerializable(typeof(SceneAccessAssetScope))]
[JsonSerializable(typeof(SceneAccessTokenPayload))]
internal sealed partial class SceneAccessEnvelopeJsonContext : JsonSerializerContext
{
}
