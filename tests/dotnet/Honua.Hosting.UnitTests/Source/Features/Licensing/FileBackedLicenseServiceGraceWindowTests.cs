// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging;
using static Honua.Server.Tests.Features.Licensing.LicenseGraceTestHelpers;

namespace Honua.Server.Tests.Features.Licensing;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.LicenseManagement)]
public sealed class FileBackedLicenseServiceGraceWindowTests
{
    [UnitTest]
    public async Task RevalidateAsync_TransientSecretResolverFault_EntersBoundedGraceWindowWithAlertAndTelemetry()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var expiresAt = start.AddDays(10);
        var license = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, expiresAt);
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(license.LicenseData));
        var alerts = new RecordingLicenseAlertNotifier();
        var logger = new RecordingLogger();

        using var metrics = new MetricCounterRecorder(LicenseTelemetry.Metrics.GraceEntries);
        using var service = CreateService(
            new LicenseOptions
            {
                Edition = HonuaEdition.Pro,
                LicenseContentSecretRef = "aws:secretsmanager:honua/license-pro",
                GracePeriodHours = 48,
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = license.PublicKeySetting,
                },
            },
            logger,
            clock,
            resolver,
            alerts);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var initial = service.GetSnapshot();
            initial.IsValid.Should().BeTrue();
            initial.InGracePeriod.Should().BeFalse();
            initial.LastVerifiedAt.Should().Be(start);
            initial.GraceDeadline.Should().BeNull();

            resolver.SetFailure(new HttpRequestException("secret endpoint timed out"));
            clock.Advance(TimeSpan.FromMinutes(1));
            await service.RevalidateAsync(CancellationToken.None);

            var snapshot = service.GetSnapshot();
            snapshot.IsValid.Should().BeTrue();
            snapshot.ValidationState.Should().Be(LicenseValidationState.Valid);
            snapshot.InGracePeriod.Should().BeTrue();
            snapshot.LastVerifiedAt.Should().Be(start);
            snapshot.GraceDeadline.Should().Be(start.AddHours(48));
            snapshot.GraceReason.Should().Be("secret-resolution-failed");
            service.IsBlocked.Should().BeFalse();
            service.InGracePeriod.Should().BeTrue();
            service.GraceDeadline.Should().Be(start.AddHours(48));

            var status = service.GetCurrentStatus();
            status.InGracePeriod.Should().BeTrue();
            status.GraceDeadline.Should().Be(start.AddHours(48));
            status.LastVerifiedAt.Should().Be(start);
            status.DaysUntilExpiry.Should().Be(10);

            var summary = FileBackedLicenseService.ToHealthSummary(snapshot, clock);
            summary.InGracePeriod.Should().BeTrue();
            summary.GraceDeadline.Should().Be(start.AddHours(48));
            summary.LastVerifiedAt.Should().Be(start);

            logger.Entries.Should().Contain(entry => entry.EventId == 10019 && entry.Level == LogLevel.Warning);
            metrics.Total.Should().BeGreaterThanOrEqualTo(1);
            await WaitUntilAsync(() => alerts.Events.Any(e => e.Kind == LicenseAlertKind.GraceEntered));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task RevalidateAsync_MinorClockSkew_EntersGraceAndRecoversWhenClockCatchesUp()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var initial = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Pro,
            new SignedLicenseTestOptions { IssuedAt = start.AddHours(-1), ExpiresAt = start.AddDays(30) });
        var skewed = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Pro,
            new SignedLicenseTestOptions { IssuedAt = start.AddMinutes(20), ExpiresAt = start.AddDays(60) });
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(initial.LicenseData));

        using var service = CreateService(
            new LicenseOptions
            {
                Edition = HonuaEdition.Pro,
                LicenseContentSecretRef = "aws:secretsmanager:honua/license-pro",
                GracePeriodHours = 24,
                MinorClockSkewToleranceMinutes = 60,
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = initial.PublicKeySetting,
                },
            },
            new RecordingLogger(),
            clock,
            resolver);

        await service.StartAsync(CancellationToken.None);
        try
        {
            resolver.SetContent(Encoding.UTF8.GetString(skewed.LicenseData));
            await service.RevalidateAsync(CancellationToken.None);

            var inGrace = service.GetSnapshot();
            inGrace.IsValid.Should().BeTrue();
            inGrace.InGracePeriod.Should().BeTrue();
            inGrace.GraceReason.Should().Be("clock-skew");
            service.IsBlocked.Should().BeFalse();

            clock.Advance(TimeSpan.FromMinutes(16));
            await service.RevalidateAsync(CancellationToken.None);

            var recovered = service.GetSnapshot();
            recovered.IsValid.Should().BeTrue();
            recovered.InGracePeriod.Should().BeFalse();
            recovered.ExpiresAt.Should().Be(start.AddDays(60));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task RevalidateAsync_TamperedSignatureDuringGrace_FailsClosedImmediately()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(30));
        var tampered = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(30), tamperSignature: true);
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(valid.LicenseData));

        using var service = CreateService(
            new LicenseOptions
            {
                Edition = HonuaEdition.Pro,
                LicenseContentSecretRef = "aws:secretsmanager:honua/license-pro",
                GracePeriodHours = 48,
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = valid.PublicKeySetting,
                },
            },
            new RecordingLogger(),
            clock,
            resolver);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            resolver.SetFailure(new TimeoutException("temporary secret outage"));
            await service.RevalidateAsync(CancellationToken.None);
            service.InGracePeriod.Should().BeTrue();

            resolver.SetContent(Encoding.UTF8.GetString(tampered.LicenseData));
            await service.RevalidateAsync(CancellationToken.None);

            var failed = service.GetSnapshot();
            failed.IsValid.Should().BeFalse();
            failed.InGracePeriod.Should().BeFalse();
            failed.GraceDeadline.Should().BeNull();
            failed.ValidationState.Should().Be(LicenseValidationState.InvalidSignature);
            service.IsBlocked.Should().BeTrue();
            token.IsCancellationRequested.Should().BeTrue();
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task RevalidateAsync_RevokedLicenseId_FailsClosedImmediatelyWithoutGrace()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(30));
        var options = new LicenseOptions
        {
            Edition = HonuaEdition.Pro,
            LicenseContent = Encoding.UTF8.GetString(valid.LicenseData),
            GracePeriodHours = 48,
            TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [LicenseTestSupport.KeyId] = valid.PublicKeySetting,
            },
        };
        var logger = new RecordingLogger();
        using var service = CreateService(options, logger, clock);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            options.RevokedLicenseIds.Add("lic-test-338");
            await service.RevalidateAsync(CancellationToken.None);

            var snapshot = service.GetSnapshot();
            snapshot.IsValid.Should().BeFalse();
            snapshot.InGracePeriod.Should().BeFalse();
            snapshot.ValidationState.Should().Be(LicenseValidationState.Revoked);
            service.IsBlocked.Should().BeTrue();
            token.IsCancellationRequested.Should().BeTrue();
            logger.Entries.Should().Contain(entry => entry.EventId == 10022 && entry.Level == LogLevel.Error);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task GetSnapshot_GraceDeadlineExpires_EnforcesDenialAndNeverExtendsOnRepeatedFaults()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(15));
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(valid.LicenseData));
        var alerts = new RecordingLicenseAlertNotifier();
        var logger = new RecordingLogger();

        using var service = CreateService(
            new LicenseOptions
            {
                Edition = HonuaEdition.Pro,
                LicenseContentSecretRef = "aws:secretsmanager:honua/license-pro",
                GracePeriodHours = 24,
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = valid.PublicKeySetting,
                },
            },
            logger,
            clock,
            resolver,
            alerts);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            resolver.SetFailure(new HttpRequestException("secret outage"));
            await service.RevalidateAsync(CancellationToken.None);

            var expectedDeadline = start.AddHours(24);
            service.GraceDeadline.Should().Be(expectedDeadline);

            clock.Advance(TimeSpan.FromHours(23).Add(TimeSpan.FromMinutes(59)));
            await service.RevalidateAsync(CancellationToken.None);
            service.InGracePeriod.Should().BeTrue();
            service.GraceDeadline.Should().Be(expectedDeadline);
            service.IsBlocked.Should().BeFalse();

            clock.Advance(TimeSpan.FromMinutes(1));
            var expired = service.GetSnapshot();
            expired.IsValid.Should().BeFalse();
            expired.InGracePeriod.Should().BeFalse();
            expired.GraceDeadline.Should().BeNull();
            expired.ValidationState.Should().Be(LicenseValidationState.Expired);
            service.IsBlocked.Should().BeTrue();
            token.IsCancellationRequested.Should().BeTrue();

            clock.Advance(TimeSpan.FromHours(1));
            await service.RevalidateAsync(CancellationToken.None);
            service.IsBlocked.Should().BeTrue();
            service.InGracePeriod.Should().BeFalse();
            logger.Entries.Should().Contain(entry => entry.EventId == 10020 && entry.Level == LogLevel.Error);
            await WaitUntilAsync(() => alerts.Events.Any(e => e.Kind == LicenseAlertKind.GraceExpired));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task GraceDeadline_CappedAtSignedLicenseExpiry_EnforcesSignedDeadline()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var signedExpiry = start.AddHours(12);
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, signedExpiry);
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(valid.LicenseData));

        using var service = CreateService(
            new LicenseOptions
            {
                Edition = HonuaEdition.Pro,
                LicenseContentSecretRef = "aws:secretsmanager:honua/license-pro",
                GracePeriodHours = 48,
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = valid.PublicKeySetting,
                },
            },
            new RecordingLogger(),
            clock,
            resolver);

        await service.StartAsync(CancellationToken.None);
        try
        {
            resolver.SetFailure(new HttpRequestException("secret outage"));
            await service.RevalidateAsync(CancellationToken.None);

            service.InGracePeriod.Should().BeTrue();
            service.GraceDeadline.Should().Be(signedExpiry);

            clock.Advance(TimeSpan.FromHours(12));
            service.IsBlocked.Should().BeTrue();
            service.InGracePeriod.Should().BeFalse();
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }
}
