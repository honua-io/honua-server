// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Honua.Server.Features.Admin;
using Honua.Server.Features.HealthCheck;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.HealthCheck;

[Protocol(TestProtocols.Health)]
[Operation(Operations.HealthCheck)]
public sealed class LicenseHealthChecksTests
{
    [UnitTest]
    public void LicenseDeepProbeCheck_InGracePeriod_ReturnsReadyWithGraceHeaders()
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var graceDeadline = now.AddHours(48);
        var snapshot = CreateGraceSnapshot(new GraceSnapshotSpec
        {
            Now = now,
            ExpiresAt = now.AddDays(10),
            GraceDeadline = graceDeadline,
            GraceReason = "secret-resolution-failed",
        });
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.GetSnapshot().Returns(snapshot);
        var probe = new LicenseDeepProbeCheck(licensing, clock);

        var result = probe.Evaluate(ReadinessResult.Ready());

        result.IsReady.Should().BeTrue();
        result.StatusCode.Should().Be(200);
        result.Headers.Should().NotBeNull();
        result.Headers![LicenseDeepProbeCheck.InGracePeriodHeader].Should().Be("true");
        result.Headers[LicenseDeepProbeCheck.GraceDeadlineHeader].Should().Be(graceDeadline.ToString("O"));
        result.Headers[LicenseDeepProbeCheck.DaysUntilExpiryHeader].Should().Be("10");
    }

    [UnitTest]
    public void LicenseDeepProbeCheck_InvalidPaidLicense_ReturnsNotReadyWithReasonCode()
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var snapshot = CreateExpiredSnapshot(now);
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.GetSnapshot().Returns(snapshot);
        var probe = new LicenseDeepProbeCheck(licensing, clock);

        var result = probe.Evaluate(ReadinessResult.Ready());

        result.IsReady.Should().BeFalse();
        result.StatusCode.Should().Be(503);
        result.ReasonCode.Should().Be(ReadinessReasonCodes.LicenseUnavailable);
        result.Headers![LicenseDeepProbeCheck.InGracePeriodHeader].Should().Be("false");
    }

    [UnitTest]
    public async Task LicenseHealthCheck_GracePeriodAndExpiryWarning_ReportsDegradedWithTelemetryData()
    {
        var clock = new TransitionClock();
        var now = clock.GetUtcNow();
        var graceDeadline = now.AddHours(36);
        var snapshot = CreateGraceSnapshot(new GraceSnapshotSpec
        {
            Now = now,
            ExpiresAt = now.AddDays(12),
            GraceDeadline = graceDeadline,
            GraceReason = "license-file-missing",
        });
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.GetSnapshot().Returns(snapshot);
        var check = new LicenseHealthCheck(
            licensing,
            Options.Create(new LicenseOptions { ExpiryWarningDays = 30 }),
            clock);

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Data["inGracePeriod"].Should().Be(true);
        result.Data["graceDeadline"].Should().Be(graceDeadline.ToString("O"));
        result.Data["graceReason"].Should().Be("license-file-missing");
        result.Data["lastVerifiedAt"].Should().Be(now.AddMinutes(-5).ToString("O"));
        result.Data["daysUntilExpiry"].Should().Be(12);
    }

    [UnitTest]
    public async Task LicenseHealthCheck_ExpiredPaidLicense_ReportsUnhealthy()
    {
        var clock = new TransitionClock();
        var snapshot = CreateExpiredSnapshot(clock.GetUtcNow());
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.GetSnapshot().Returns(snapshot);
        var check = new LicenseHealthCheck(licensing, Options.Create(new LicenseOptions()), clock);

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Data["isValid"].Should().Be(false);
        result.Data["inGracePeriod"].Should().Be(false);
    }

    [UnitTest]
    public void LicenseStatusResponseMapper_MapsGraceFieldsAndDaysUntilExpiry()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var lastVerified = now.AddMinutes(-10);
        var graceDeadline = lastVerified.AddHours(48);
        var status = new LicenseStatus(
            HonuaEdition.Pro,
            IsValid: true,
            ExpiresAt: now.AddDays(14),
            LicensedTo: "Honua Operator",
            ValidationState: LicenseValidationState.Valid,
            LicenseId: "lic-grace-1")
        {
            LastVerifiedAt = lastVerified,
            InGracePeriod = true,
            GraceDeadline = graceDeadline,
            GraceReason = "secret-resolution-failed",
            EvaluatedAt = now,
        };

        var response = LicenseStatusResponseMapper.FromStatus(status, expiryWarningDays: 30);

        response.InGracePeriod.Should().BeTrue();
        response.LastVerifiedAt.Should().Be(lastVerified);
        response.GraceDeadline.Should().Be(graceDeadline);
        response.GraceReason.Should().Be("secret-resolution-failed");
        response.DaysUntilExpiry.Should().Be(14);
        response.ExpiryWarning.Should().BeTrue();
    }

    [UnitTest]
    public void OpsLicenseAlertNotifier_BuildNotification_FormatsExpiryAndGraceAlerts()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var expiryAlert = OpsLicenseAlertNotifier.BuildNotification(new LicenseAlertEvent
        {
            Kind = LicenseAlertKind.ExpiryWarning,
            Edition = HonuaEdition.Enterprise,
            LicenseId = "lic-ent-1",
            ExpiresAt = now.AddHours(24),
            DaysUntilExpiry = 1,
            ThresholdHours = 24,
            OccurredAt = now,
        });
        var graceAlert = OpsLicenseAlertNotifier.BuildNotification(new LicenseAlertEvent
        {
            Kind = LicenseAlertKind.GraceEntered,
            Edition = HonuaEdition.Pro,
            LicenseId = "lic-pro-1",
            GraceDeadline = now.AddHours(48),
            GraceReason = "secret-resolution-failed",
            LastVerifiedAt = now.AddMinutes(-2),
            OccurredAt = now,
        });

        expiryAlert.Source.Should().Be("licensing");
        expiryAlert.Severity.Should().Be(AlertSeverity.Critical);
        expiryAlert.Attributes!["thresholdHours"].Should().Be("24");
        graceAlert.Source.Should().Be("licensing");
        graceAlert.Severity.Should().Be(AlertSeverity.Warning);
        graceAlert.Attributes!["graceReason"].Should().Be("secret-resolution-failed");
    }

    private static LicenseSnapshot CreateGraceSnapshot(GraceSnapshotSpec spec)
        => new(
            HonuaEdition.Pro,
            IsValid: true,
            LicenseValidationState.Valid,
            spec.ExpiresAt,
            "Honua Operator",
            "lic-test-338",
            spec.Now.AddDays(-5),
            [],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            SnapshotVersion: 2,
            KeyId: "test-key")
        {
            LastVerifiedAt = spec.Now.AddMinutes(-5),
            InGracePeriod = true,
            GraceDeadline = spec.GraceDeadline,
            GraceReason = spec.GraceReason,
        };

    private static LicenseSnapshot CreateExpiredSnapshot(DateTimeOffset now)
        => new(
            HonuaEdition.Pro,
            IsValid: false,
            LicenseValidationState.Expired,
            now.AddDays(-1),
            "Honua Operator",
            "lic-test-338",
            now.AddDays(-5),
            [],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            SnapshotVersion: 2,
            KeyId: "test-key")
        {
            LastVerifiedAt = now.AddMinutes(-5),
        };

    private sealed record GraceSnapshotSpec
    {
        public required DateTimeOffset Now { get; init; }

        public required DateTimeOffset ExpiresAt { get; init; }

        public required DateTimeOffset GraceDeadline { get; init; }

        public required string GraceReason { get; init; }
    }
}
