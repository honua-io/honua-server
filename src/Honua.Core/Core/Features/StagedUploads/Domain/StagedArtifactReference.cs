// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;

namespace Honua.Core.Features.StagedUploads.Domain;

// Describes one immutable completed upload. Jobs persist only Reference, which names no provider,
// location or credential and grants nothing without the submitter's claim.
public sealed record StagedArtifactReference
{
    public const int CurrentContractVersion = 1;
    public const string TransientRetention = "transient";

    private const string ReferencePrefix = "honua-staged:v1:";
    private const string ReferenceIdFormat = "N";

    public int ContractVersion { get; init; } = CurrentContractVersion;
    public required string Reference { get; init; }
    public required string Submitter { get; init; }
    public required string MediaType { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public string RetentionClass { get; init; } = TransientRetention;

    public static StagedArtifactReference For(StagedUploadSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session is not { CompletedAt: { } completedAt, ContentKey: not null })
        {
            throw new ArgumentException("Only a completed upload has an artifact.", nameof(session));
        }

        return new StagedArtifactReference
        {
            Reference = ReferencePrefix + session.SessionId.ToString(ReferenceIdFormat),
            Submitter = session.Request.OwnerId,
            MediaType = session.Request.MediaType,
            SizeBytes = session.Request.SizeBytes,
            Sha256 = Convert.ToHexStringLower(session.Request.Sha256),
            CreatedAt = completedAt,
            ExpiresAt = session.ExpiresAt,
        };
    }

    public static bool TryParseSessionId([NotNullWhen(true)] string? reference, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        return reference is not null
            && reference.StartsWith(ReferencePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(reference.AsSpan(ReferencePrefix.Length), ReferenceIdFormat, out sessionId);
    }
}
