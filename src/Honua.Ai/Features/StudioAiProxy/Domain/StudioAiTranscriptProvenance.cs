// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Signing;

namespace Honua.Ai.StudioAiProxy.Domain;

public sealed class StudioAiTranscriptCertification
{
    [JsonPropertyName("candidateId")] public string CandidateId { get; init; } = string.Empty;
    [JsonPropertyName("tenantId")] public string TenantId { get; init; } = string.Empty;
    [JsonPropertyName("releaseId")] public string ReleaseId { get; init; } = string.Empty;
    [JsonPropertyName("endpointIdentity")] public string EndpointIdentity { get; init; } = string.Empty;
    [JsonPropertyName("actionId")] public string ActionId { get; init; } = string.Empty;
    [JsonPropertyName("runNonce")] public string RunNonce { get; init; } = string.Empty;

    // The canonical actor of the authenticated chat caller. Resolved by the server, never read from the wire.
    [JsonIgnore] public string RequestedBy { get; init; } = string.Empty;
}

public sealed class StudioAiSignedTranscript
{
    internal const string CurrentSchemaVersion = "honua.studio-ai.transcript.v2";

    [JsonRequired, JsonPropertyName("schemaVersion")] public string SchemaVersion { get; init; } = CurrentSchemaVersion;
    [JsonRequired, JsonPropertyName("canonicalization")] public string Canonicalization { get; init; } = "honua-canonical-json-v1";
    [JsonRequired, JsonPropertyName("digestAlgorithm")] public string DigestAlgorithm { get; init; } = "sha-256";
    [JsonRequired, JsonPropertyName("signatureAlgorithm")] public string SignatureAlgorithm { get; init; } = MlDsa65.Algorithm;
    [JsonPropertyName("keyId")] public required string KeyId { get; init; }
    [JsonPropertyName("canonicalTranscript")] public required string CanonicalTranscript { get; init; }
    [JsonPropertyName("transcriptDigest")] public required string TranscriptDigest { get; init; }
    [JsonPropertyName("signature")] public required string Signature { get; init; }
}

public sealed class StudioAiTranscriptSigningManifest
{
    [JsonPropertyName("requiredForCertification")] public bool RequiredForCertification { get; init; } = true;
    [JsonPropertyName("keys")] public IReadOnlyList<StudioAiTranscriptVerificationKey> Keys { get; init; } = [];
}

public sealed class StudioAiTranscriptVerificationKey
{
    [JsonPropertyName("keyId")] public required string KeyId { get; init; }
    [JsonPropertyName("algorithm")] public string Algorithm { get; init; } = MlDsa65.Algorithm;
    [JsonPropertyName("publicKey")] public required string PublicKey { get; init; }
    [JsonPropertyName("fingerprint")] public required string Fingerprint { get; init; }
    [JsonPropertyName("notBefore")] public DateTimeOffset? NotBefore { get; init; }
    [JsonPropertyName("notAfter")] public DateTimeOffset? NotAfter { get; init; }
    [JsonPropertyName("revoked")] public bool Revoked { get; init; }
}
