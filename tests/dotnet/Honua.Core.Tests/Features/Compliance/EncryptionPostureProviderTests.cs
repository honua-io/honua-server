// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Compliance;
using Honua.Core.Features.Compliance.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Compliance;

public sealed class EncryptionPostureProviderTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void InitialPosture_ReportsVersionOne()
    {
        var provider = CreateProvider();
        var posture = provider.GetPosture();

        posture.ActiveKeyVersion.Should().Be(1);
        posture.RetainedKeyVersions.Should().Be(1);
        posture.LastRotationAt.Should().BeNull("no rotation has occurred yet");
        posture.Algorithms.Should().Contain("aes-256-gcm");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rotate_AppendsVersion_AndRetainsPrevious()
    {
        var provider = CreateProvider();

        var outcome = await provider.RotateAsync(requestedBy: "operator@honua.io", CancellationToken.None);

        outcome.Succeeded.Should().BeTrue();
        outcome.PreviousVersion.Should().Be(1);
        outcome.NewVersion.Should().Be(2);
        // The message must NOT claim real cipher rotation. Pin the posture-only framing
        // so a future refactor can't quietly reintroduce the "new encryptions use the
        // new version; existing ciphertext remains decryptable" overclaim.
        outcome.Message.Should().Contain("posture advanced",
            "the rotation endpoint advances the compliance posture counter, not cipher material");
        outcome.Message.Should().Contain("IConnectionEncryptionService",
            "the message must point operators at the service responsible for actual key-material rotation");
        outcome.Message.Should().NotContain("new encryptions use the new version",
            "the provider does not own encryption — that language belongs to IConnectionEncryptionService");
        outcome.Message.Should().NotContain("existing ciphertext remains decryptable",
            "no ciphertext is touched by this endpoint");
        outcome.AuditRecorded.Should().BeTrue("the audit write succeeded");

        var posture = provider.GetPosture();
        posture.ActiveKeyVersion.Should().Be(2);
        posture.RetainedKeyVersions.Should().Be(2,
            "previous version is retained in the auditor-facing posture timeline");
        posture.LastRotationAt.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rotate_IsAuditLogged()
    {
        var audit = new CapturingAuditLog();
        var provider = CreateProvider(audit);

        await provider.RotateAsync("alice", CancellationToken.None);

        audit.Events.Should().HaveCount(1);
        var evt = audit.Events[0];
        evt.EventType.Should().Be(AuditEventType.ConfigChange);
        evt.Action.Should().Be("encryption.key.rotate");
        evt.Actor.Should().Be("alice");
        evt.ResourceType.Should().Be("encryption-key");
        evt.Outcome.Should().Be(AuditOutcome.Success);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rotate_AuditTokenIsDecoupledFromCallerToken()
    {
        // SOC 2 CC6 / FedRAMP IR-4: a committed rotation must persist its audit event
        // even if the caller disconnects mid-write. The audit token must be internal,
        // independent of the request-aborted token.
        var audit = new TokenCapturingAuditLog();
        var provider = CreateProvider(audit);
        using var cts = new CancellationTokenSource();

        var outcome = await provider.RotateAsync("alice", cts.Token);

        outcome.Succeeded.Should().BeTrue();
        audit.CapturedTokens.Should().HaveCount(1);
        cts.Cancel();
        audit.CapturedTokens[0].IsCancellationRequested.Should().BeFalse(
            "cancelling the caller token after RotateAsync returned must not retroactively cancel the audit token");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rotate_TwiceQuickly_DoesNotDeadlockOrSkipVersions()
    {
        var provider = CreateProvider();

        var first = await provider.RotateAsync("op", CancellationToken.None);
        var second = await provider.RotateAsync("op", CancellationToken.None);

        first.NewVersion.Should().Be(2);
        second.PreviousVersion.Should().Be(2);
        second.NewVersion.Should().Be(3);

        var posture = provider.GetPosture();
        posture.ActiveKeyVersion.Should().Be(3);
        posture.RetainedKeyVersions.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rotate_Concurrent_AllVersionsUniqueAndContiguous()
    {
        var provider = CreateProvider();
        const int rotations = 32;

        var tasks = new Task<Honua.Core.Features.Compliance.Domain.KeyRotationOutcome>[rotations];
        for (var i = 0; i < rotations; i++)
        {
            tasks[i] = provider.RotateAsync($"op-{i}", CancellationToken.None);
        }

        var outcomes = await Task.WhenAll(tasks);

        outcomes.Should().AllSatisfy(o => o.Succeeded.Should().BeTrue());
        outcomes.Select(o => o.NewVersion).Should().OnlyHaveUniqueItems();
        outcomes.Select(o => o.NewVersion).Should().BeEquivalentTo(Enumerable.Range(2, rotations));

        var posture = provider.GetPosture();
        posture.ActiveKeyVersion.Should().Be(rotations + 1);
        posture.RetainedKeyVersions.Should().Be(rotations + 1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Rotate_WhenAuditWriteFails_StillSucceedsButReportsAuditNotRecorded()
    {
        // the in-memory posture must still advance (Succeeded = true) even when the
        // audit trail write fails, but the outcome must distinguish "rotated" from "rotated
        // AND auditable" instead of unconditionally claiming the audit event was recorded.
        var audit = new ThrowingAuditLog();
        var provider = CreateProvider(audit);

        var outcome = await provider.RotateAsync("alice", CancellationToken.None);

        outcome.Succeeded.Should().BeTrue("the in-memory posture always advances once committed");
        outcome.AuditRecorded.Should().BeFalse("the audit-log write threw");
        outcome.Message.Should().Contain("audit-log write failed");

        var posture = provider.GetPosture();
        posture.ActiveKeyVersion.Should().Be(2, "the posture advances independently of the audit write");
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
        posture.PostQuantum.HybridTlsPosture.Should().BeOneOf("runtime-capable", "unverified");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetPosture_WhenStudioAiTranscriptSigningConfigured_IncludesTranscriptSurface()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StudioAiProxy:Enabled"] = "true",
                ["StudioAiProxy:TranscriptSigning:KeyId"] = "transcript-key-1",
                ["StudioAiProxy:TranscriptSigning:KeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/1234abcd-12ab-34cd-56ef-1234567890ab",
            })
            .Build();
        var provider = CreateProvider(configuration: configuration);

        var posture = provider.GetPosture();
        posture.PostQuantum!.SigningSurfaces.Should().Contain(new[] { "licensing", "studio-ai-transcripts" });
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void IsStudioAiTranscriptSigningConfigured_RejectsDisabledOrAliasArn()
    {
        var aliasConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StudioAiProxy:Enabled"] = "true",
                ["StudioAiProxy:TranscriptSigning:KeyId"] = "transcript-key-1",
                ["StudioAiProxy:TranscriptSigning:KeyArn"] = "arn:aws:kms:us-east-1:123456789012:alias/transcript",
            })
            .Build();
        InMemoryEncryptionPostureProvider.IsStudioAiTranscriptSigningConfigured(aliasConfig).Should().BeFalse();

        var disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StudioAiProxy:Enabled"] = "false",
                ["StudioAiProxy:TranscriptSigning:KeyId"] = "transcript-key-1",
                ["StudioAiProxy:TranscriptSigning:KeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/1234abcd-12ab-34cd-56ef-1234567890ab",
            })
            .Build();
        InMemoryEncryptionPostureProvider.IsStudioAiTranscriptSigningConfigured(disabledConfig).Should().BeFalse();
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

internal sealed class TokenCapturingAuditLog : IAuditLog
{
    public List<CancellationToken> CapturedTokens { get; } = new();

    public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        CapturedTokens.Add(cancellationToken);
        return Task.FromResult<string?>("audit-test");
    }
}

internal sealed class ThrowingAuditLog : IAuditLog
{
    public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Simulated audit sink outage.");
}
