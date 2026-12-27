// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Licensing;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.LicenseManagement)]
public sealed class FileBackedLicenseServiceEditionUploadTests
{
    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(HonuaEdition.Pro)]
    [InlineData(HonuaEdition.Community)]
    public async Task UploadLicenseAsync_LowerThanConfiguredEdition_RejectsWithoutMutatingStateOrCancelling(
        HonuaEdition lowerEdition)
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var active = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Enterprise,
            new SignedLicenseTestOptions { IssuedAt = now.AddDays(-2), ExpiresAt = now.AddDays(60) });
        var lower = LicenseTestSupport.CreateSignedLicenseWithOptions(
            lowerEdition,
            new SignedLicenseTestOptions { IssuedAt = now.AddMinutes(-1), ExpiresAt = now.AddDays(90) });
        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.LicensePath, active.LicenseData);
        using var service = CreateService(new LicenseServiceSpec { LicensePath = directory.LicensePath, PublicKeySetting = active.PublicKeySetting, ConfiguredEdition = HonuaEdition.Enterprise, Clock = clock });
        await service.StartAsync(CancellationToken.None);
        var originalSnapshot = service.GetSnapshot();
        var operationToken = service.OperationCancellation;
        var cancelCallbacks = 0;
        using var registration = operationToken.Register(() => Interlocked.Increment(ref cancelCallbacks));

        var result = await UploadAsync(service, lower);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain(lowerEdition.ToString()).And.Contain(HonuaEdition.Enterprise.ToString());
        service.GetSnapshot().Should().BeEquivalentTo(originalSnapshot);
        service.IsBlocked.Should().BeFalse();
        operationToken.IsCancellationRequested.Should().BeFalse();
        Volatile.Read(ref cancelCallbacks).Should().Be(0);
        File.Exists(directory.UploadedPath).Should().BeFalse();
        (await File.ReadAllBytesAsync(directory.LicensePath)).Should().Equal(active.LicenseData);

        var applyException = await Assert.ThrowsAsync<LicenseUploadRejectedException>(
            () => service.ApplyLicenseAsync(lower.LicenseData, CancellationToken.None));
        applyException.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        File.Exists(directory.UploadedPath).Should().BeFalse();
        (await File.ReadAllBytesAsync(directory.LicensePath)).Should().Equal(active.LicenseData);
        await service.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task UploadLicenseAsync_LowerThanConfiguredEdition_LeavesExistingUploadedOverrideUntouched()
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var active = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Enterprise,
            new SignedLicenseTestOptions { IssuedAt = now.AddDays(-2), ExpiresAt = now.AddDays(60) });
        var lower = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Pro,
            new SignedLicenseTestOptions { IssuedAt = now.AddMinutes(-1), ExpiresAt = now.AddDays(90) });
        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.UploadedPath, active.LicenseData);
        await File.WriteAllBytesAsync(directory.LicensePath, active.LicenseData);
        using var service = CreateService(new LicenseServiceSpec { LicensePath = directory.LicensePath, PublicKeySetting = active.PublicKeySetting, ConfiguredEdition = HonuaEdition.Enterprise, Clock = clock });
        await service.StartAsync(CancellationToken.None);

        var result = await UploadAsync(service, lower);

        result.Success.Should().BeFalse();
        (await File.ReadAllBytesAsync(directory.UploadedPath)).Should().Equal(active.LicenseData);
        (await File.ReadAllBytesAsync(directory.LicensePath)).Should().Equal(active.LicenseData);
        service.GetSnapshot().Edition.Should().Be(HonuaEdition.Enterprise);
        service.GetSnapshot().IsValid.Should().BeTrue();
        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(HonuaEdition.Enterprise, HonuaEdition.Enterprise)]
    [InlineData(HonuaEdition.Pro, HonuaEdition.Enterprise)]
    public async Task UploadLicenseAsync_ValidRenewalOrUpgrade_Succeeds(
        HonuaEdition configuredEdition,
        HonuaEdition uploadedEdition)
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var initial = LicenseTestSupport.CreateSignedLicenseWithOptions(
            configuredEdition,
            new SignedLicenseTestOptions { IssuedAt = now.AddDays(-5), ExpiresAt = now.AddDays(30) });
        var renewal = LicenseTestSupport.CreateSignedLicenseWithOptions(
            uploadedEdition,
            new SignedLicenseTestOptions { IssuedAt = now.AddMinutes(-1), ExpiresAt = now.AddDays(90) });
        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.LicensePath, initial.LicenseData);
        using var service = CreateService(new LicenseServiceSpec { LicensePath = directory.LicensePath, PublicKeySetting = initial.PublicKeySetting, ConfiguredEdition = configuredEdition, Clock = clock });
        await service.StartAsync(CancellationToken.None);
        var operationToken = service.OperationCancellation;

        var result = await UploadAsync(service, renewal);

        result.Success.Should().BeTrue(result.Message);
        service.GetSnapshot().Edition.Should().Be(uploadedEdition);
        service.GetSnapshot().IsValid.Should().BeTrue();
        service.GetSnapshot().ExpiresAt.Should().Be(now.AddDays(90));
        operationToken.IsCancellationRequested.Should().BeFalse();
        (await File.ReadAllBytesAsync(directory.UploadedPath)).Should().Equal(renewal.LicenseData);
        (await File.ReadAllBytesAsync(directory.LicensePath)).Should().Equal(renewal.LicenseData);
        await service.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task UploadLicenseAsync_UnconfiguredEdition_ValidLowerEditionAppliesCleanlyWithoutBricking()
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var enterprise = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Enterprise,
            new SignedLicenseTestOptions { IssuedAt = now.AddDays(-2), ExpiresAt = now.AddDays(60) });
        var pro = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Pro,
            new SignedLicenseTestOptions { IssuedAt = now.AddMinutes(-1), ExpiresAt = now.AddDays(90) });
        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.LicensePath, enterprise.LicenseData);
        using var service = CreateService(new LicenseServiceSpec { LicensePath = directory.LicensePath, PublicKeySetting = enterprise.PublicKeySetting, ConfiguredEdition = null, Clock = clock });
        await service.StartAsync(CancellationToken.None);
        var operationToken = service.OperationCancellation;

        var result = await UploadAsync(service, pro);

        result.Success.Should().BeTrue(result.Message);
        service.GetSnapshot().Edition.Should().Be(HonuaEdition.Pro);
        service.GetSnapshot().IsValid.Should().BeTrue();
        service.GetSnapshot().ValidationState.Should().Be(LicenseValidationState.Valid);
        service.IsBlocked.Should().BeFalse();
        operationToken.IsCancellationRequested.Should().BeFalse();
        await service.StopAsync(CancellationToken.None);

        using var restarted = CreateService(new LicenseServiceSpec { LicensePath = directory.LicensePath, PublicKeySetting = enterprise.PublicKeySetting, ConfiguredEdition = null, Clock = clock });
        await restarted.StartAsync(CancellationToken.None);
        restarted.GetSnapshot().Edition.Should().Be(HonuaEdition.Pro);
        restarted.GetSnapshot().IsValid.Should().BeTrue();
        await restarted.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task RevalidateAsync_UnconfiguredEditionWithInvalidReplacement_StillFailsClosedAtCurrentEdition()
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var enterprise = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Enterprise,
            new SignedLicenseTestOptions { IssuedAt = now.AddDays(-2), ExpiresAt = now.AddDays(60) });
        var tampered = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Pro,
            new SignedLicenseTestOptions
            {
                IssuedAt = now.AddMinutes(-1),
                ExpiresAt = now.AddDays(90),
                TamperSignature = true
            });
        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.LicensePath, enterprise.LicenseData);
        using var service = CreateService(new LicenseServiceSpec { LicensePath = directory.LicensePath, PublicKeySetting = enterprise.PublicKeySetting, ConfiguredEdition = null, Clock = clock });
        await service.StartAsync(CancellationToken.None);
        var operationToken = service.OperationCancellation;

        await File.WriteAllBytesAsync(directory.LicensePath, tampered.LicenseData);
        await service.RevalidateAsync(CancellationToken.None);

        service.GetSnapshot().Edition.Should().Be(HonuaEdition.Enterprise);
        service.GetSnapshot().IsValid.Should().BeFalse();
        service.GetSnapshot().ValidationState.Should().Be(LicenseValidationState.InvalidSignature);
        operationToken.IsCancellationRequested.Should().BeTrue();
        await service.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task ExpiryCancellationCallback_CrossThreadSnapshotRead_DoesNotDeadlockOnRuntimeLock()
    {
        var clock = new TransitionClock();
        var expiresAt = clock.GetUtcNow().AddMinutes(5);
        var license = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Enterprise, expiresAt);
        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.LicensePath, license.LicenseData);
        using var service = CreateService(new LicenseServiceSpec { LicensePath = directory.LicensePath, PublicKeySetting = license.PublicKeySetting, ConfiguredEdition = HonuaEdition.Enterprise, Clock = clock });
        await service.StartAsync(CancellationToken.None);
        var crossThreadReadCompleted = false;
        var callbackObservedBlocked = false;
        using var registration = service.OperationCancellation.Register(() =>
        {
            var probe = Task.Run(() =>
            {
                var snapshot = service.GetSnapshot();
                return !snapshot.IsValid && service.IsBlocked;
            });
            crossThreadReadCompleted = probe.Wait(TimeSpan.FromSeconds(5));
            callbackObservedBlocked = crossThreadReadCompleted && probe.Result;
        });

        clock.Advance(TimeSpan.FromMinutes(6));
        var expired = service.GetSnapshot();

        expired.IsValid.Should().BeFalse();
        expired.ValidationState.Should().Be(LicenseValidationState.Expired);
        crossThreadReadCompleted.Should().BeTrue("OperationCancellation callbacks must run outside _runtimeLock");
        callbackObservedBlocked.Should().BeTrue();
        await service.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task StartAsync_RevokedUploadedOverride_AdoptsNewerConfiguredRenewal()
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var revoked = LicenseTestSupport.CreateSignedLicenseWithOptions(HonuaEdition.Enterprise,
            new SignedLicenseTestOptions { LicenseId = "lic-revoked-01", IssuedAt = now.AddDays(-10), ExpiresAt = now.AddDays(30) });
        var renewed = LicenseTestSupport.CreateSignedLicenseWithOptions(HonuaEdition.Enterprise,
            new SignedLicenseTestOptions { LicenseId = "lic-renewed-02", IssuedAt = now.AddMinutes(-5), ExpiresAt = now.AddDays(90) });
        using var directory = new TemporaryLicenseDirectory();
        await File.WriteAllBytesAsync(directory.UploadedPath, revoked.LicenseData);
        await File.WriteAllBytesAsync(directory.LicensePath, renewed.LicenseData);

        var options = new LicenseOptions
        {
            Edition = HonuaEdition.Enterprise,
            AllowAdminUpload = true,
            LicensePath = directory.LicensePath,
            RevokedLicenseIds = ["lic-revoked-01"],
            TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [LicenseTestSupport.KeyId] = revoked.PublicKeySetting,
            },
        };
        using var service = new FileBackedLicenseService(
            Options.Create(options), new MlDsaLicenseSignatureVerifier(), NullLogger<FileBackedLicenseService>.Instance, timeProvider: clock);

        await service.StartAsync(CancellationToken.None);
        try
        {
            service.GetSnapshot().IsValid.Should().BeTrue();
            service.GetSnapshot().LicenseId.Should().Be("lic-renewed-02");
            service.IsBlocked.Should().BeFalse();
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<LicenseUploadResult> UploadAsync(FileBackedLicenseService service, SignedLicenseTestFile license)
    {
        using var stream = new MemoryStream(license.LicenseData);
        return await service.UploadLicenseAsync(stream, CancellationToken.None);
    }

    private static FileBackedLicenseService CreateService(LicenseServiceSpec spec)
        => new(
            Options.Create(new LicenseOptions
            {
                Edition = spec.ConfiguredEdition,
                AllowAdminUpload = true,
                LicensePath = spec.LicensePath,
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = spec.PublicKeySetting,
                },
            }),
            new MlDsaLicenseSignatureVerifier(),
            NullLogger<FileBackedLicenseService>.Instance,
            timeProvider: spec.Clock);

    private sealed record LicenseServiceSpec
    {
        public required string LicensePath { get; init; }
        public required string PublicKeySetting { get; init; }
        public HonuaEdition? ConfiguredEdition { get; init; }
        public required TimeProvider Clock { get; init; }
    }

    private sealed class TemporaryLicenseDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

        public string LicensePath => Path.Join(_directory.FullName, "license.honua-license.json");

        public string UploadedPath => LicensePath + ".uploaded";

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
