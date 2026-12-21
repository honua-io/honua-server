// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Server.Features.Admin.Models;

public sealed record CreateUploadSessionRequest
{
    public required string FileName { get; init; }
    public required string MediaType { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
}

public sealed record UploadSessionResponse
{
    public int ContractVersion { get; init; } = StagedArtifactReference.CurrentContractVersion;
    public required Guid SessionId { get; init; }
    public required string State { get; init; }
    public required string FileName { get; init; }
    public required string MediaType { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
    public required int PartSizeBytes { get; init; }
    public required int PartCount { get; init; }
    public required IReadOnlyList<int> AcknowledgedParts { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public StagedArtifactReference? Artifact { get; init; }

    public static UploadSessionResponse From(StagedUploadSession session) => new()
    {
        SessionId = session.SessionId,
        State = session.State.ToString().ToLowerInvariant(),
        FileName = session.Request.FileName,
        MediaType = session.Request.MediaType,
        SizeBytes = session.Request.SizeBytes,
        Sha256 = Convert.ToHexStringLower(session.Request.Sha256),
        PartSizeBytes = session.PartSizeBytes,
        PartCount = session.PartCount,
        AcknowledgedParts = [.. session.Parts.Select(part => part.Number)],
        CreatedAt = session.CreatedAt,
        ExpiresAt = session.ExpiresAt,
        Artifact = session.State == StagedUploadState.Completed ? StagedArtifactReference.For(session) : null,
    };
}

public sealed record UploadPartResponse
{
    public int ContractVersion { get; init; } = StagedArtifactReference.CurrentContractVersion;
    public required int PartNumber { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }

    public static UploadPartResponse From(StagedUploadPart part) => new()
    {
        PartNumber = part.Number,
        SizeBytes = part.SizeBytes,
        Sha256 = Convert.ToHexStringLower(part.Sha256),
    };
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CreateUploadSessionRequest))]
[JsonSerializable(typeof(UploadSessionResponse))]
[JsonSerializable(typeof(UploadPartResponse))]
[JsonSerializable(typeof(StagedArtifactReference))]
internal sealed partial class StagedUploadJsonContext : JsonSerializerContext;
