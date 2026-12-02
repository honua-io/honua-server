// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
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
        var alerts = new RecordingLicenseAlertNotifier();
        var logs = new ConcurrentQueue<LogEntry>();
        using var dir = new TempLicenseFileFixture(initial.LicenseData);
        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateProFileOptions(dir.Path, initial.PublicKeySetting, graceHours: 24),
            Clock = clock,
            Logger = CreateRecordingLogger(logs),
            AlertNotifier = alerts,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            await VerifyMissingFileGraceAndRecoveryAsync(service, new MissingFileRenewalContext(dir.Path, renewed.LicenseData, clock));
            service.GetSnapshot().ExpiresAt.Should().Be(renewedExpiry);
            logs.Should().Contain(entry => entry.EventId == 10021 && entry.Level == LogLevel.Information);
            await WaitUntilAsync(() => alerts.Events.Any(e => e.Kind == LicenseAlertKind.GraceRecovered));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [UnitTest]
    public async Task ExpiryWarnings_ConfigurableLeadTimes_EmitLogsAlertsAndTelemetryOnce()
    {
        var clock = new TransitionClock();
        var valid = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, clock.GetUtcNow().AddDays(31));
        var alerts = new RecordingLicenseAlertNotifier();
        var logs = new ConcurrentQueue<LogEntry>();
        using var metrics = new MetricCounterRecorder(LicenseTelemetry.Metrics.ExpiryWarnings);
        using var service = CreateService(new LicenseTestServiceSpec
        {
            Options = CreateWarningOptions(valid),
            Clock = clock,
            Logger = CreateRecordingLogger(logs),
            AlertNotifier = alerts,
        });

        await service.StartAsync(CancellationToken.None);
        try
        {
            alerts.Events.Should().BeEmpty();
            await AdvanceAcrossThresholdsAsync(service, clock);

            await WaitUntilAsync(() => alerts.Events.Count(e => e.Kind == LicenseAlertKind.ExpiryWarning) == 4);
            alerts.Events.Select(e => e.ThresholdHours).Should().BeEquivalentTo([720, 168, 24, 6]);
            logs.Count(entry => entry.EventId == 10015).Should().Be(3);
            logs.Count(entry => entry.EventId == 10018).Should().Be(1);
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
            var options = CreateProFileOptions(path, initial.PublicKeySetting);
            options.EnableHotReloadWatcher = true;
            using var service = CreateService(new LicenseTestServiceSpec { Options = options, Clock = clock });

            await service.StartAsync(CancellationToken.None);
            try
            {
                await ReplaceAtomicallyAsync(directory.FullName, path, renewed.LicenseData);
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

    private static async Task VerifyMissingFileGraceAndRecoveryAsync(
        FileBackedLicenseService service,
        MissingFileRenewalContext context)
    {
        File.Delete(context.Path);
        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await service.RevalidateAsync(CancellationToken.None);

        service.GetSnapshot().InGracePeriod.Should().BeTrue();
        service.GetSnapshot().GraceReason.Should().Be("license-file-missing");
        service.IsBlocked.Should().BeFalse();

        await File.WriteAllBytesAsync(context.Path, context.RenewedData);
        context.Clock.Advance(TimeSpan.FromMinutes(1));
        await service.RevalidateAsync(CancellationToken.None);

        var recovered = service.GetSnapshot();
        recovered.IsValid.Should().BeTrue();
        recovered.InGracePeriod.Should().BeFalse();
        recovered.GraceDeadline.Should().BeNull();
        recovered.LastVerifiedAt.Should().Be(context.Clock.GetUtcNow());
    }

    private readonly record struct MissingFileRenewalContext(string Path, byte[] RenewedData, TransitionClock Clock);

    private static LicenseOptions CreateWarningOptions(SignedLicenseTestFile license)
        => new()
        {
            Edition = HonuaEdition.Pro,
            LicenseContent = Encoding.UTF8.GetString(license.LicenseData),
            ExpiryWarningLeadHours = [720, 168, 24, 6],
            TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [LicenseTestSupport.KeyId] = license.PublicKeySetting,
            },
        };

    private static async Task AdvanceAcrossThresholdsAsync(FileBackedLicenseService service, TransitionClock clock)
    {
        foreach (var step in new[]
        {
            TimeSpan.FromDays(1),
            TimeSpan.FromDays(23),
            TimeSpan.FromDays(6),
            TimeSpan.FromHours(18),
        })
        {
            clock.Advance(step);
            await service.RevalidateAsync(CancellationToken.None);
        }

        await service.RevalidateAsync(CancellationToken.None);
    }

    private static async Task ReplaceAtomicallyAsync(string directory, string path, byte[] data)
    {
        var tempPath = Path.Join(directory, "license.renewed.tmp");
        await File.WriteAllBytesAsync(tempPath, data);
        File.Move(tempPath, path, overwrite: true);
    }

    private sealed class TempLicenseFileFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

        public TempLicenseFileFixture(byte[] initialData)
        {
            Path = System.IO.Path.Join(_directory.FullName, "license.honua-license.json");
            File.WriteAllBytes(Path, initialData);
        }

        public string Path { get; }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
