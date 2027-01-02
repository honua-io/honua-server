// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Honua.Core.Features.Compliance.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Compliance.Services;

// Reports configured encryption posture metadata without mutating cryptographic keys.
public sealed partial class InMemoryEncryptionPostureProvider
{
    private static readonly ReadOnlyCollection<string> DefaultAlgorithms =
        new List<string> { "aes-256-gcm", "pbkdf2-sha256-100000" }.AsReadOnly();

    private static readonly ReadOnlyCollection<string> DefaultPostQuantumSigningAlgorithms =
        new List<string> { "ml-dsa-65" }.AsReadOnly();

    private static readonly ReadOnlyCollection<string> DefaultPostQuantumSigningSurfaces =
        new List<string> { "licensing" }.AsReadOnly();

    private readonly IOptionsMonitor<ComplianceOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _initialIssuedAt;

    public InMemoryEncryptionPostureProvider(
        IOptionsMonitor<ComplianceOptions> options,
        Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<InMemoryEncryptionPostureProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _timeProvider = timeProvider;
        _initialIssuedAt = _timeProvider.GetUtcNow();
    }

    public EncryptionPosture GetPosture()
    {
        var opts = _options.CurrentValue;

        return new EncryptionPosture
        {
            FipsMode = ResolveFipsMode(opts),
            FipsSource = ResolveFipsSource(opts),
            Algorithms = ResolveList(opts.Encryption.Algorithms, DefaultAlgorithms),
            ActiveKeyVersion = 1,
            RetainedKeyVersions = 1,
            ActiveKeyIssuedAt = _initialIssuedAt,
            LastRotationAt = null,
            PostQuantum = BuildPostQuantumPosture(
                opts.Encryption,
                new PostQuantumRuntimeCapabilities
                {
                    NativeMlDsaSupported = MLDsa.IsSupported,
                    NativeMlKemSupported = MLKem.IsSupported,
                }),
        };
    }

    internal static PostQuantumPosture BuildPostQuantumPosture(
        ComplianceEncryptionOptions encryption,
        PostQuantumRuntimeCapabilities capabilities) => new()
        {
            SigningAlgorithms = ResolveList(encryption.PostQuantumSigningAlgorithms, DefaultPostQuantumSigningAlgorithms),
            SigningSurfaces = ResolveList(encryption.PostQuantumSigningSurfaces, DefaultPostQuantumSigningSurfaces),
            NativeMlDsaSupported = capabilities.NativeMlDsaSupported,
            NativeMlKemSupported = capabilities.NativeMlKemSupported,
            HybridTlsPosture = ResolveHybridTlsPosture(encryption, capabilities),
        };

    private static ReadOnlyCollection<string> ResolveList(
        List<string> configured,
        ReadOnlyCollection<string> defaults)
        => configured.Count > 0 ? new List<string>(configured).AsReadOnly() : defaults;

    private static string ResolveHybridTlsPosture(
        ComplianceEncryptionOptions encryption,
        PostQuantumRuntimeCapabilities capabilities)
    {
        if (encryption.HybridTlsAttested)
        {
            return "operator-attested";
        }

        return capabilities.NativeMlKemSupported ? "runtime-capable" : "unverified";
    }

    public Task<KeyRotationOutcome> RotateAsync(string requestedBy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(new KeyRotationOutcome
        {
            Succeeded = false,
            PreviousVersion = 1,
            NewVersion = 1,
            RotatedAt = _timeProvider.GetUtcNow(),
            AuditRecorded = false,
            Message = "In-memory compliance key-version rotation is disabled because it does not rotate cryptographic keys across tasks or restarts. Rotate wrapping keys in your managed KMS or Vault Transit provider.",
        });
    }

    private static bool ResolveFipsMode(ComplianceOptions opts)
    {
        if (opts.Encryption.FipsModeAttested)
        {
            return true;
        }

        var fipsEnabledHint = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_SECURITY_CRYPTOGRAPHY_USEFIPS");
        return string.Equals(fipsEnabledHint, "1", StringComparison.Ordinal)
            || string.Equals(fipsEnabledHint, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveFipsSource(ComplianceOptions opts)
    {
        if (opts.Encryption.FipsModeAttested)
        {
            return "operator-attested";
        }

        var fipsEnabledHint = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_SECURITY_CRYPTOGRAPHY_USEFIPS");
        if (string.Equals(fipsEnabledHint, "1", StringComparison.Ordinal)
            || string.Equals(fipsEnabledHint, "true", StringComparison.OrdinalIgnoreCase))
        {
            return "runtime-environment-variable";
        }

        return "unverified";
    }

    internal readonly record struct PostQuantumRuntimeCapabilities
    {
        public bool NativeMlDsaSupported { get; init; }

        public bool NativeMlKemSupported { get; init; }
    }
}
