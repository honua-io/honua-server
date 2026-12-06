// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Compliance.Domain;

// Key-version fields are an auditor timeline and are not cipher key material.
public sealed record EncryptionPosture
{
    // FipsMode is the operator attestation or the DOTNET_SYSTEM_SECURITY_CRYPTOGRAPHY_USEFIPS hint recorded in FipsSource, not an OS probe.
    public required bool FipsMode { get; init; }

    public required string FipsSource { get; init; }

    public required IReadOnlyList<string> Algorithms { get; init; }

    public required int ActiveKeyVersion { get; init; }

    public required int RetainedKeyVersions { get; init; }

    public DateTimeOffset? ActiveKeyIssuedAt { get; init; }

    public DateTimeOffset? LastRotationAt { get; init; }

    public PostQuantumPosture? PostQuantum { get; init; }
}

public sealed record PostQuantumPosture
{
    public required IReadOnlyList<string> SigningAlgorithms { get; init; }

    public required IReadOnlyList<string> SigningSurfaces { get; init; }

    public required bool NativeMlDsaSupported { get; init; }

    public required bool NativeMlKemSupported { get; init; }

    public required string HybridTlsPosture { get; init; }
}
