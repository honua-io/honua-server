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
public sealed class FileBackedLicenseServiceAlertsAndHotReloadTests
{
    [UnitTest]
    public async Task RevalidateAsync_TransientMissingFile_EntersGraceAndRecoversOnRenewal()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var initial = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, start.AddDays(20));
        var renewedExpiry = start.AddDays(90);
        var renewed = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, renewedExpiry);
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Join(directory.FullName, "license.honua-license.json");
        try
        {
            await File.WriteAllBytesAsync(path, initial.LicenseData);
            var alerts = new RecordingLicenseAlertNotifier();
            var logger = new RecordingLogger();
            using var service = CreateService(
                new LicenseOptions
                {
                    Edition = HonuaEdition.Pro,
                    LicensePath = path,
                    GracePeriodHours = 24,
                    EnableHotReloadWatcher = false,
                    TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [LicenseTestSupport.KeyId] = initial.PublicKeySetting,
                    },
                },
                logger,
                clock,
                alertNotifier: alerts);

            await service.StartAsync(CancellationToken.None);
            try
            {
                File.Delete(path);
                clock.Advance(TimeSpan.FromMinutes(1));
                await service.RevalidateAsync(CancellationToken.None);

                service.GetSnapshot().InGracePeriod.Should().BeTrue();
                service.GetSnapshot().GraceReason.Should().Be("license-file-missing");
                service.IsBlocked.Should().BeFalse();

                await File.WriteAllBytesAsync(path, renewed.LicenseData);
                clock.Advance(TimeSpan.FromMinutes(1));
                await service.RevalidateAsync(CancellationToken.None);

                var recovered = service.GetSnapshot();
                recovered.IsValid.Should().BeTrue();
                recovered.InGracePeriod.Should().BeFalse();
                recovered.GraceDeadline.Should().BeNull();
                recovered.ExpiresAt.Should().Be(renewedExpiry);
                recovered.LastVerifiedAt.Should().Be(clock.GetUtcNow());
                logger.Entries.Should().Contain(entry => entry.EventId == 10021 && entry.Level == LogLevel.Information);
                await WaitUntilAsync(() => alerts.Events.Any(e => e.Kind == LicenseAlertKind.GraceRecovered));
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [UnitTest]
    public async Task ExpiryWarnings_ConfigurableLeadTimes_EmitLogsAlertsAndTelemetryOnce()
    {
        var clock = new TransitionClock();
        var start = clock.GetUtcNow();
        var expiresAt = start.AddDays(31);
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, expiresAt);
        var alerts = new RecordingLicenseAlertNotifier();
        var logger = new RecordingLogger();

        using var metrics = new MetricCounterRecorder(LicenseTelemetry.Metrics.ExpiryWarnings);
        using var service = CreateService(
            new LicenseOptions
            {
                Edition = HonuaEdition.Pro,
                LicenseContent = Encoding.UTF8.GetString(valid.LicenseData),
                ExpiryWarningLeadHours = [720, 168, 24, 6],
                TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [LicenseTestSupport.KeyId] = valid.PublicKeySetting,
                },
            },
            logger,
            clock,
            alertNotifier: alerts);

        await service.StartAsync(CancellationToken.None);
        try
        {
            alerts.Events.Should().BeEmpty();

            clock.Advance(TimeSpan.FromDays(1));
            await service.RevalidateAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromDays(23));
            await service.RevalidateAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromDays(6));
            await service.RevalidateAsync(CancellationToken.None);
            clock.Advance(TimeSpan.FromHours(18));
            await service.RevalidateAsync(CancellationToken.None);
            await service.RevalidateAsync(CancellationToken.None);

            await WaitUntilAsync(() => alerts.Events.Count(e => e.Kind == LicenseAlertKind.ExpiryWarning) == 4);
            alerts.Events.Select(e => e.ThresholdHours).Should().BeEquivalentTo([720, 168, 24, 6]);
            logger.Entries.Count(entry => entry.EventId == 10015).Should().Be(3);
            logger.Entries.Count(entry => entry.EventId == 10018).Should().Be(1);
            metrics.Total.Should().BeGreaterThanOrEqualTo(4);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task HotReloadWatcher_ReplacedLicenseFile_ReloadsWithoutRestart()
    {
        var clock = new TransitionClock();
        var initial = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, clock.GetUtcNow().AddDays(10));
        var renewedExpiry = clock.GetUtcNow().AddDays(90);
        var renewed = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, renewedExpiry);
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Join(directory.FullName, "license.honua-license.json");
        try
        {
            await File.WriteAllBytesAsync(path, initial.LicenseData);
            using var service = CreateService(
                new LicenseOptions
                {
                    Edition = HonuaEdition.Pro,
                    LicensePath = path,
                    EnableHotReloadWatcher = true,
                    TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [LicenseTestSupport.KeyId] = initial.PublicKeySetting,
                    },
                },
                new RecordingLogger(),
                clock);

            await service.StartAsync(CancellationToken.None);
            try
            {
                var tempPath = Path.Join(directory.FullName, "license.renewed.tmp");
                await File.WriteAllBytesAsync(tempPath, renewed.LicenseData);
                File.Move(tempPath, path, overwrite: true);

                await WaitUntilAsync(() => service.GetSnapshot().ExpiresAt == renewedExpiry);
                service.GetSnapshot().IsValid.Should().BeTrue();
                service.GetSnapshot().InGracePeriod.Should().BeFalse();
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
