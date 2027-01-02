// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Compliance;
using Honua.Core.Features.Compliance.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Core.Tests.Features.Compliance;

public sealed class EncryptionPostureProviderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void InitialPosture_ReportsVersionOneAndDefaultAlgorithms()
    {
        var provider = CreateProvider();
        var posture = provider.GetPosture();

        posture.ActiveKeyVersion.Should().Be(1);
        posture.RetainedKeyVersions.Should().Be(1);
        posture.LastRotationAt.Should().BeNull("no rotation has occurred yet");
        posture.Algorithms.Should().Equal("aes-256-gcm", "pbkdf2-sha256-100000");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rotate_IsDisabled_LeavesVersionUnchangedAndDoesNotAudit()
    {
        var audit = new CapturingAuditLog();
        var provider = CreateProvider(audit);

        var outcome = await provider.RotateAsync(requestedBy: "operator@honua.io", CancellationToken.None);

        outcome.Succeeded.Should().BeFalse("in-memory rotation must not claim to rotate cryptographic keys");
        outcome.PreviousVersion.Should().Be(1);
        outcome.NewVersion.Should().Be(1);
        outcome.AuditRecorded.Should().BeFalse();
        outcome.Message.Should().Contain("disabled");
        audit.Events.Should().BeEmpty("a disabled rotation must not record an encryption.key.rotate success event");

        var posture = provider.GetPosture();
        posture.ActiveKeyVersion.Should().Be(1);
        posture.RetainedKeyVersions.Should().Be(1);
        posture.LastRotationAt.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void AddCompliance_ConfiguredAlgorithmList_ReplacesDefaultsInsteadOfAppending()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Compliance:Encryption:Algorithms:0"] = "aes-256-gcm",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCompliance(configuration);

        using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<InMemoryEncryptionPostureProvider>();
        var posture = provider.GetPosture();

        posture.Algorithms.Should().Equal("aes-256-gcm");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void AddCompliance_UnsetAlgorithmLists_UsesBuiltInDefaults()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCompliance(configuration);

        using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<InMemoryEncryptionPostureProvider>();
        var posture = provider.GetPosture();

        posture.Algorithms.Should().Equal("aes-256-gcm", "pbkdf2-sha256-100000");
        posture.PostQuantum!.SigningAlgorithms.Should().Equal("ml-dsa-65");
        posture.PostQuantum.SigningSurfaces.Should().Equal("licensing");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void OperatorAttestedFipsMode_IsHonoured()
    {
        var opts = new ComplianceOptions
        {
            Encryption = new ComplianceEncryptionOptions
            {
                FipsModeAttested = true,
                Algorithms = new List<string> { "aes-256-gcm" },
            },
        };

        var provider = new InMemoryEncryptionPostureProvider(
            new TestOptionsMonitor<ComplianceOptions>(opts),
            BuildScopeFactory(NullAuditLog.Instance),
            TimeProvider.System,
            NullLogger<InMemoryEncryptionPostureProvider>.Instance);

        var posture = provider.GetPosture();
        posture.FipsMode.Should().BeTrue();
        posture.FipsSource.Should().Be("operator-attested");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void InitialPosture_ReportsOnlyActivePostQuantumSigningSurfaces()
    {
        var provider = CreateProvider();
        var posture = provider.GetPosture();

        posture.PostQuantum.Should().NotBeNull();
        posture.PostQuantum!.SigningAlgorithms.Should().Contain("ml-dsa-65");
        posture.PostQuantum.SigningSurfaces.Should().Contain("licensing");
        posture.PostQuantum.SigningSurfaces.Should().NotContain("studio-ai-transcripts");
        posture.PostQuantum.HybridTlsPosture.Should().Be(
            posture.PostQuantum.NativeMlKemSupported ? "runtime-capable" : "unverified");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildPostQuantumPosture_ReflectsAttestationAndRuntimeCapabilities()
    {
        var attested = InMemoryEncryptionPostureProvider.BuildPostQuantumPosture(
            new ComplianceEncryptionOptions { HybridTlsAttested = true },
            new InMemoryEncryptionPostureProvider.PostQuantumRuntimeCapabilities
            {
                NativeMlDsaSupported = false,
                NativeMlKemSupported = false,
            });
        attested.HybridTlsPosture.Should().Be("operator-attested");
        attested.NativeMlDsaSupported.Should().BeFalse();
        attested.NativeMlKemSupported.Should().BeFalse();

        var runtimeCapable = InMemoryEncryptionPostureProvider.BuildPostQuantumPosture(
            new ComplianceEncryptionOptions { HybridTlsAttested = false },
            new InMemoryEncryptionPostureProvider.PostQuantumRuntimeCapabilities
            {
                NativeMlDsaSupported = true,
                NativeMlKemSupported = true,
            });
        runtimeCapable.HybridTlsPosture.Should().Be("runtime-capable");
        runtimeCapable.NativeMlDsaSupported.Should().BeTrue();
        runtimeCapable.NativeMlKemSupported.Should().BeTrue();

        var unverified = InMemoryEncryptionPostureProvider.BuildPostQuantumPosture(
            new ComplianceEncryptionOptions { HybridTlsAttested = false },
            new InMemoryEncryptionPostureProvider.PostQuantumRuntimeCapabilities
            {
                NativeMlDsaSupported = false,
                NativeMlKemSupported = false,
            });
        unverified.HybridTlsPosture.Should().Be("unverified");
    }

    private static InMemoryEncryptionPostureProvider CreateProvider(
        IAuditLog? audit = null,
        IConfiguration? configuration = null) =>
        new(
            new TestOptionsMonitor<ComplianceOptions>(new ComplianceOptions()),
            BuildScopeFactory(audit ?? NullAuditLog.Instance, configuration),
            TimeProvider.System,
            NullLogger<InMemoryEncryptionPostureProvider>.Instance);

    private static IServiceScopeFactory BuildScopeFactory(IAuditLog audit, IConfiguration? configuration = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(audit);
        if (configuration is not null)
        {
            services.AddSingleton(configuration);
        }

        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }
}

internal sealed class CapturingAuditLog : IAuditLog
{
    public List<AuditEvent> Events { get; } = new();

    public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        Events.Add(auditEvent);
        return Task.FromResult<string?>("audit-test");
    }
}
