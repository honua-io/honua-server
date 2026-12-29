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
        var license = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(10));
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(license.LicenseData));
        var alerts = new RecordingLicenseAlertNotifier();
        var logger = CreateMockLogger();

        using var metrics = new MetricCounterRecorder(LicenseTelemetry.Metrics.GraceEntries);
        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateProSecretOptions(license.PublicKeySetting, graceHours: 48),
            Clock = clock,
            Logger = logger,
            Resolver = resolver,
            AlertNotifier = alerts,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            service.GetSnapshot().LastVerifiedAt.Should().Be(start);
            resolver.SetFailure(new HttpRequestException("secret endpoint timed out"));
            clock.Advance(TimeSpan.FromMinutes(1));
            await service.RevalidateAsync(CancellationToken.None);

            AssertActiveGraceStatus(service, clock, start);
            GetLoggedEntries(logger).Should().Contain(entry => entry.EventId == 10019 && entry.Level == LogLevel.Warning);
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
        var options = CreateProSecretOptions(initial.PublicKeySetting, graceHours: 24);
        options.MinorClockSkewToleranceMinutes = 60;

        using var service = CreateService(new LicenseTestServiceSpec { Options = options, Clock = clock, Resolver = resolver });
        await service.StartAsync(CancellationToken.None);
        try
        {
            resolver.SetContent(Encoding.UTF8.GetString(skewed.LicenseData));
            await service.RevalidateAsync(CancellationToken.None);
            service.GetSnapshot().InGracePeriod.Should().BeTrue();
            service.GetSnapshot().GraceReason.Should().Be("clock-skew");

            clock.Advance(TimeSpan.FromMinutes(16));
            await service.RevalidateAsync(CancellationToken.None);
            service.GetSnapshot().InGracePeriod.Should().BeFalse();
            service.GetSnapshot().ExpiresAt.Should().Be(start.AddDays(60));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task RevalidateAsync_TamperedSignatureDuringGrace_FailsClosedAndBlocksLaterGraceFallback()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(30));
        var tampered = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(30), tamperSignature: true);
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(valid.LicenseData));

        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateProSecretOptions(valid.PublicKeySetting, graceHours: 48),
            Clock = clock,
            Resolver = resolver,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            resolver.SetFailure(new TimeoutException("temporary secret outage"));
            await service.RevalidateAsync(CancellationToken.None);
            service.InGracePeriod.Should().BeTrue();

            resolver.SetContent(Encoding.UTF8.GetString(tampered.LicenseData));
            await service.RevalidateAsync(CancellationToken.None);
            AssertHardFailedState(service, LicenseValidationState.InvalidSignature, token);

            resolver.SetFailure(new HttpRequestException("subsequent transient outage"));
            await service.RevalidateAsync(CancellationToken.None);
            service.IsBlocked.Should().BeTrue();
            service.InGracePeriod.Should().BeFalse();
            service.GetSnapshot().ValidationState.Should().Be(LicenseValidationState.InvalidSignature);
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
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, clock.GetUtcNow().AddDays(30));
        var logger = CreateMockLogger();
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
        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = options,
            Clock = clock,
            Logger = logger,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            options.RevokedLicenseIds.Add("lic-test-338");
            await service.RevalidateAsync(CancellationToken.None);

            AssertHardFailedState(service, LicenseValidationState.Revoked, token);
            GetLoggedEntries(logger).Should().Contain(entry => entry.EventId == 10022 && entry.Level == LogLevel.Error);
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
        var logger = CreateMockLogger();

        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateProSecretOptions(valid.PublicKeySetting, graceHours: 24),
            Clock = clock,
            Logger = logger,
            Resolver = resolver,
            AlertNotifier = alerts,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            resolver.SetFailure(new HttpRequestException("secret outage"));
            await service.RevalidateAsync(CancellationToken.None);

            clock.Advance(TimeSpan.FromHours(23).Add(TimeSpan.FromMinutes(59)));
            await service.RevalidateAsync(CancellationToken.None);
            service.GraceDeadline.Should().Be(start.AddHours(24));
            service.IsBlocked.Should().BeFalse();

            clock.Advance(TimeSpan.FromMinutes(1));
            AssertHardFailedState(service, LicenseValidationState.Expired, token);
            GetLoggedEntries(logger).Should().Contain(entry => entry.EventId == 10020 && entry.Level == LogLevel.Error);
            await WaitUntilAsync(() => alerts.Events.Any(e => e.Kind == LicenseAlertKind.GraceExpired));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task RevalidateAsync_FirstFaultAfterGraceDeadline_BlocksOperationsImmediately()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(15));
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(valid.LicenseData));

        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateProSecretOptions(valid.PublicKeySetting, graceHours: 24),
            Clock = clock,
            Resolver = resolver,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            resolver.SetFailure(new HttpRequestException("secret outage after long pause"));
            clock.Advance(TimeSpan.FromHours(25));
            await service.RevalidateAsync(CancellationToken.None);

            AssertHardFailedState(service, LicenseValidationState.Expired, token);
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
        var signedExpiry = clock.GetUtcNow().AddHours(12);
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, signedExpiry);
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(valid.LicenseData));

        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateProSecretOptions(valid.PublicKeySetting, graceHours: 48),
            Clock = clock,
            Resolver = resolver,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            resolver.SetFailure(new HttpRequestException("secret outage"));
            await service.RevalidateAsync(CancellationToken.None);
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

    [UnitTest]
    public async Task ClockRollback_BeyondTolerance_FailsClosedAndCancelsOperations()
    {
        var clock = new RollbackTestClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var valid = LicenseTestSupport.CreateSignedLicenseWithOptions(
            HonuaEdition.Pro,
            new SignedLicenseTestOptions
            {
                IssuedAt = clock.GetUtcNow().AddHours(-2),
                ExpiresAt = clock.GetUtcNow().AddDays(10),
            });
        var resolver = new MutableSecretResolver(Encoding.UTF8.GetString(valid.LicenseData));

        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateProSecretOptions(valid.PublicKeySetting, graceHours: 24),
            Clock = clock,
            Resolver = resolver,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            var token = service.OperationCancellation;
            clock.MoveBack(TimeSpan.FromHours(2));
            await service.RevalidateAsync(CancellationToken.None);

            AssertHardFailedState(service, LicenseValidationState.Malformed, token);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private static void AssertActiveGraceStatus(
        FileBackedLicenseService service,
        TransitionClock clock,
        DateTimeOffset start)
    {
        var expectedDeadline = start.AddHours(48);
        var snapshot = service.GetSnapshot();
        snapshot.IsValid.Should().BeTrue();
        snapshot.ValidationState.Should().Be(LicenseValidationState.Valid);
        snapshot.InGracePeriod.Should().BeTrue();
        snapshot.LastVerifiedAt.Should().Be(start);
        snapshot.GraceDeadline.Should().Be(expectedDeadline);
        snapshot.GraceReason.Should().Be("secret-resolution-failed");
        service.IsBlocked.Should().BeFalse();

        var status = service.GetCurrentStatus();
        status.InGracePeriod.Should().BeTrue();
        status.GraceDeadline.Should().Be(expectedDeadline);
        status.LastVerifiedAt.Should().Be(start);
        status.DaysUntilExpiry.Should().Be(10);

        var summary = FileBackedLicenseService.ToHealthSummary(snapshot, clock);
        summary.InGracePeriod.Should().BeTrue();
        summary.GraceDeadline.Should().Be(expectedDeadline);
    }

    private static void AssertHardFailedState(
        FileBackedLicenseService service,
        LicenseValidationState expectedState,
        CancellationToken originalToken)
    {
        var snapshot = service.GetSnapshot();
        snapshot.IsValid.Should().BeFalse();
        snapshot.InGracePeriod.Should().BeFalse();
        snapshot.GraceDeadline.Should().BeNull();
        snapshot.ValidationState.Should().Be(expectedState);
        service.IsBlocked.Should().BeTrue();
        originalToken.IsCancellationRequested.Should().BeTrue();
    }

    private sealed class RollbackTestClock(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void MoveBack(TimeSpan delta) => _now -= delta;
    }
}
