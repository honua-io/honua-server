// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Licensing;

internal sealed record LicenseTestServiceSpec
{
    public required LicenseOptions Options { get; init; }

    public required TimeProvider Clock { get; init; }

    public ILogger<FileBackedLicenseService>? Logger { get; init; }

    public ILicenseContentSecretResolver? Resolver { get; init; }

    public ILicenseAlertNotifier? AlertNotifier { get; init; }
}

internal static class LicenseGraceTestHelpers
{
    public static FileBackedLicenseService CreateService(LicenseTestServiceSpec spec)
        => new(
            Options.Create(spec.Options),
            new MlDsaLicenseSignatureVerifier(),
            new LicenseServiceCollaborators
            {
                Logger = spec.Logger ?? CreateMockLogger(),
                SecretResolvers = spec.Resolver is null ? null : [spec.Resolver],
                TimeProvider = spec.Clock,
                AlertNotifier = spec.AlertNotifier,
            });

    public static LicenseOptions CreateProSecretOptions(string publicKeySetting, int graceHours = 48)
        => new()
        {
            Edition = HonuaEdition.Pro,
            LicenseContentSecretRef = "aws:secretsmanager:honua/license-pro",
            GracePeriodHours = graceHours,
            TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [LicenseTestSupport.KeyId] = publicKeySetting,
            },
        };

    public static LicenseOptions CreateProFileOptions(string path, string publicKeySetting, int graceHours = 24)
        => new()
        {
            Edition = HonuaEdition.Pro,
            LicensePath = path,
            GracePeriodHours = graceHours,
            EnableHotReloadWatcher = false,
            TrustedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [LicenseTestSupport.KeyId] = publicKeySetting,
            },
        };

    public static ILogger<FileBackedLicenseService> CreateMockLogger()
    {
        var logger = Substitute.For<ILogger<FileBackedLicenseService>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    public static LogEntry[] GetLoggedEntries(ILogger<FileBackedLicenseService> logger)
        => logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments())
            .Select(args => new LogEntry(
                (LogLevel)args[0]!,
                args[1] is EventId id ? id.Id : 0,
                args[2]?.ToString() ?? string.Empty))
            .ToArray();

    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    internal sealed class MutableSecretResolver(string content) : ILicenseContentSecretResolver
    {
        private string? _content = content;
        private Exception? _failure;

        public void SetContent(string content)
        {
            _failure = null;
            _content = content;
        }

        public void SetFailure(Exception failure)
        {
            _failure = failure;
            _content = null;
        }

        public bool CanResolve(string? secretReference)
            => !string.IsNullOrWhiteSpace(secretReference) &&
               secretReference.StartsWith("aws:secretsmanager:", StringComparison.OrdinalIgnoreCase);

        public Task<string?> ResolveLicenseContentAsync(string secretReference, CancellationToken cancellationToken = default)
            => _failure is not null
                ? Task.FromException<string?>(_failure)
                : Task.FromResult(_content);
    }

    internal sealed class RecordingLicenseAlertNotifier : ILicenseAlertNotifier
    {
        public ConcurrentQueue<LicenseAlertEvent> Events { get; } = new();

        public Task NotifyAsync(LicenseAlertEvent alertEvent, CancellationToken cancellationToken = default)
        {
            Events.Enqueue(alertEvent);
            return Task.CompletedTask;
        }
    }

    internal sealed record LogEntry(LogLevel Level, int EventId, string Message);

    internal sealed class MetricCounterRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _total;

        public MetricCounterRecorder(string instrumentName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, measurement, _, _) =>
                Interlocked.Add(ref _total, measurement));
            _listener.Start();
        }

        public long Total => Interlocked.Read(ref _total);

        public void Dispose() => _listener.Dispose();
    }
}
