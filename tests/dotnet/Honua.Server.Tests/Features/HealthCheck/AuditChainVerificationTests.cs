// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.Infrastructure.AuditLog;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.HealthCheck;

public sealed class AuditChainVerificationTests
{
    [UnitTest]
    public async Task Verifier_WhenChainBroken_PublishesBrokenSignal()
    {
        var brokenReport = new AuditIntegrityReport
        {
            Verified = false,
            RowsChecked = 42,
            UnhashedRows = 0,
            FirstBrokenAuditId = 17,
            FailureReason = "entry_hash mismatch at audit_id 17",
        };
        var service = CreateService(new FakeVerifier(brokenReport));

        await service.VerifyOnceAsync(CancellationToken.None);

        service.HasVerified.Should().BeTrue();
        service.IsChainBroken.Should().BeTrue();
        service.LastReport.Should().BeSameAs(brokenReport);
        service.LastVerifiedAt.Should().NotBeNull();
    }

    [UnitTest]
    public async Task Verifier_ThatCannotBeConstructedAtFirst_LeavesTheServerRunningAndVerifiesOnTheNextPass()
    {
        var constructions = 0;
        using var provider = new ServiceCollection()
            .AddScoped<IAuditLogIntegrityVerifier>(_ => Interlocked.Increment(ref constructions) == 1
                ? throw new InvalidOperationException("The database connection is not configured")
                : new FakeVerifier(new AuditIntegrityReport { Verified = true, RowsChecked = 1, UnhashedRows = 0 }))
            .BuildServiceProvider();
        using var service = new AuditChainVerificationBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AuditChainVerificationOptions { InitialDelay = TimeSpan.Zero, Interval = TimeSpan.FromMilliseconds(50) }),
            NullLogger<AuditChainVerificationBackgroundService>.Instance);

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!service.HasVerified && !service.ExecuteTask!.IsCompleted && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        service.ExecuteTask!.IsFaulted.Should().BeFalse();
        service.HasVerified.Should().BeTrue();
        await service.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task Verifier_WhenChainIntact_PublishesHealthySignal()
    {
        var okReport = new AuditIntegrityReport
        {
            Verified = true,
            RowsChecked = 42,
            UnhashedRows = 3,
        };
        var service = CreateService(new FakeVerifier(okReport));

        await service.VerifyOnceAsync(CancellationToken.None);

        service.HasVerified.Should().BeTrue();
        service.IsChainBroken.Should().BeFalse();
    }

    [UnitTest]
    public async Task HealthCheck_WhenChainBroken_ReportsUnhealthy()
    {
        var brokenReport = new AuditIntegrityReport
        {
            Verified = false,
            RowsChecked = 42,
            UnhashedRows = 0,
            FirstBrokenAuditId = 17,
            FailureReason = "entry_hash mismatch at audit_id 17",
        };
        var signal = new FakeSignal
        {
            HasVerified = true,
            LastVerifiedAt = DateTimeOffset.UtcNow,
            LastReport = brokenReport,
        };
        var sut = new AuditChainIntegrityHealthCheck(signal, NoPublication());

        var result = await sut.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("tampered");
    }

    [UnitTest]
    public async Task HealthCheck_WhenChainIntact_ReportsHealthy()
    {
        var signal = new FakeSignal
        {
            HasVerified = true,
            LastVerifiedAt = DateTimeOffset.UtcNow,
            LastReport = new AuditIntegrityReport { Verified = true, RowsChecked = 10, UnhashedRows = 0 },
        };
        var sut = new AuditChainIntegrityHealthCheck(signal, NoPublication());

        var result = await sut.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public async Task HealthCheck_BeforeFirstVerification_ReportsHealthy()
    {
        var sut = new AuditChainIntegrityHealthCheck(new FakeSignal { HasVerified = false }, NoPublication());

        var result = await sut.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public async Task Verifier_WhenChainIntact_PublishesTheSignedHead()
    {
        var key = Enumerable.Repeat((byte)0x21, 32).ToArray();
        var head = new AuditChainHead(12, 40, new string('c', 64));
        var anchors = new RecordingAnchorStore();
        using var service = CreateService(
            new FakeVerifier(new AuditIntegrityReport { Verified = true, RowsChecked = 12, UnhashedRows = 0, Head = head, AnchorStatus = AuditChainAnchorStatus.NotPublished }),
            anchors,
            key);

        await service.VerifyOnceAsync(CancellationToken.None);

        anchors.Written.Should().ContainSingle();
        anchors.Written[0].Sequence.Should().Be(12);
        anchors.Written[0].Verifies(key).Should().BeTrue();
    }

    [UnitTest]
    public async Task Verifier_WhenChainBroken_DoesNotMoveThePublishedHead()
    {
        var anchors = new RecordingAnchorStore();
        using var service = CreateService(
            new FakeVerifier(new AuditIntegrityReport
            {
                Verified = false,
                RowsChecked = 2,
                UnhashedRows = 0,
                FailureReason = "rows were removed from the end of the log.",
                Head = new AuditChainHead(2, 2, new string('d', 64)),
            }),
            anchors,
            Enumerable.Repeat((byte)0x21, 32).ToArray());

        await service.VerifyOnceAsync(CancellationToken.None);

        anchors.Written.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Verifier_WhenThePublishedHeadIsUnreadable_DoesNotReplaceIt()
    {
        var anchors = new RecordingAnchorStore();
        using var service = CreateService(
            new FakeVerifier(new AuditIntegrityReport
            {
                Verified = true,
                RowsChecked = 1,
                UnhashedRows = 0,
                Head = new AuditChainHead(1, 1, new string('e', 64)),
                AnchorStatus = AuditChainAnchorStatus.Unavailable,
            }),
            anchors,
            Enumerable.Repeat((byte)0x21, 32).ToArray());

        await service.VerifyOnceAsync(CancellationToken.None);

        anchors.Written.Should().BeEmpty();
    }

    [UnitTest]
    public async Task HealthCheck_WithoutExternalAnchor_StaysHealthyAndSaysSo()
    {
        var sut = new AuditChainIntegrityHealthCheck(new FakeSignal
        {
            HasVerified = true,
            LastReport = new AuditIntegrityReport { Verified = true, RowsChecked = 1, UnhashedRows = 0 },
        }, NoPublication());

        var result = await sut.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Description.Should().Contain("no external anchor is configured");
        result.Data["anchor_status"].Should().Be("NotConfigured");
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("Local")]
    public void AddAuditChainVerification_WithoutObjectStorage_RegistersNoAnchor(string? provider)
    {
        using var services = ChainVerificationServices(provider, anchorEnabled: "true");

        AssertNoAnchor(services);
    }

    [UnitTest]
    public void AddAuditChainVerification_WithTheAnchorDisabled_RegistersNoAnchor()
    {
        using var services = ChainVerificationServices("AwsS3", anchorEnabled: "false");

        AssertNoAnchor(services);
    }

    [UnitTest]
    public void AddAuditChainVerification_WithObjectStorage_RegistersAnAnchorInAProtectedFolder()
    {
        using var services = ChainVerificationServices("AwsS3", anchorEnabled: "true");

        services.GetService<IAuditChainAnchorStore>().Should().NotBeNull();
        services.GetRequiredService<AuditChainAnchorPublisher>().Should().NotBeNull();
        DeleteProtectedFolders(services).Should().Contain("audit-chain");
    }

    private static void AssertNoAnchor(ServiceProvider services)
    {
        services.GetService<IAuditChainAnchorStore>().Should().BeNull();
        services.GetRequiredService<AuditChainAnchorPublisher>().Should().NotBeNull();
        DeleteProtectedFolders(services).Should().NotContain("audit-chain");
    }

    private static ServiceProvider ChainVerificationServices(string? provider, string anchorEnabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FileStorage:Provider"] = provider ?? string.Empty,
            ["AuditLog:ChainVerification:AnchorEnabled"] = anchorEnabled,
        }).Build();

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(NSubstitute.Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.ICloudFileStorage>())
            .AddAuditChainVerification(configuration)
            .BuildServiceProvider();
    }

    private static IEnumerable<string> DeleteProtectedFolders(ServiceProvider services)
        => services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Honua.Core.Features.Infrastructure.Domain.CloudStorageOptions>>()
            .Value.DeleteProtectedFolders;

    private static AuditChainVerificationBackgroundService CreateService(
        IAuditLogIntegrityVerifier verifier,
        IAuditChainAnchorStore anchors,
        byte[] key)
    {
        var provider = new ServiceCollection()
            .AddScoped(_ => verifier)
            .AddSingleton(new AuditChainAnchorPublisher(
                new(anchors, new AuditChainKeySnapshot(Convert.ToBase64String(key))), NoPublication(), NullLogger<AuditChainAnchorPublisher>.Instance))
            .BuildServiceProvider();

        return new AuditChainVerificationBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AuditChainVerificationOptions()),
            NullLogger<AuditChainVerificationBackgroundService>.Instance);
    }

    private static AuditChainHeadPublication NoPublication()
        => new(Options.Create(new AuditChainVerificationOptions()), TimeProvider.System);

    private static AuditChainVerificationBackgroundService CreateService(IAuditLogIntegrityVerifier verifier)
    {
        var provider = new ServiceCollection()
            .AddScoped(_ => verifier)
            .BuildServiceProvider();

        return new AuditChainVerificationBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AuditChainVerificationOptions()),
            NullLogger<AuditChainVerificationBackgroundService>.Instance);
    }

    private sealed class FakeVerifier(AuditIntegrityReport report) : IAuditLogIntegrityVerifier
    {
        public Task<AuditIntegrityReport> VerifyAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(report);
    }

    private sealed class RecordingAnchorStore : IAuditChainAnchorStore
    {
        public List<AuditChainAnchor> Written { get; } = [];

        public Task<AuditChainAnchor?> ReadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Written.LastOrDefault());

        public Task<bool> WriteAsync(AuditChainAnchor anchor, CancellationToken cancellationToken = default)
        {
            Written.Add(anchor);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeSignal : IAuditChainIntegritySignal
    {
        public bool HasVerified { get; init; }
        public DateTimeOffset? LastVerifiedAt { get; init; }
        public bool IsChainBroken => LastReport is { Verified: false };
        public AuditIntegrityReport? LastReport { get; init; }
    }
}
