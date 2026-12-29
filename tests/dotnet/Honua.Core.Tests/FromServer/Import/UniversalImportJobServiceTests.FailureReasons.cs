// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed partial class UniversalImportJobServiceTests
{
    private const string KnownReason = "Import failed: the stated reason (SQL state 00000).";

    [UnitTheory]
    [InlineData(ImportFailureCodes.TargetIdsExhausted, KnownReason)]
    [InlineData(ImportFailureCodes.SourceUnreadable, KnownReason)]
    [InlineData(ImportFailureCodes.ReplaceNotApplied, KnownReason)]
    [InlineData(ImportFailureCodes.TargetHasDependencies, KnownReason)]
    [InlineData(ImportValidationErrorCodes.DuplicateKey, KnownReason)]
    [InlineData(ImportValidationErrorCodes.EmptyDataset, KnownReason)]
    [InlineData(ImportValidationErrorCodes.InvalidGeoJson, KnownReason)]
    [InlineData(ImportValidationErrorCodes.TargetSchemaNotOperational, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceSridRequired, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceSridUnsupported, KnownReason)]
    [InlineData(ImportValidationErrorCodes.TargetSridUnsupported, KnownReason)]
    [InlineData(ImportValidationErrorCodes.ProjectionUnsupported, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceSridHeterogeneous, KnownReason)]
    [InlineData(ImportValidationErrorCodes.CsvOptionsInvalid, KnownReason)]
    [InlineData(ImportValidationErrorCodes.GeometryTooLarge, KnownReason)]
    [InlineData(ImportValidationErrorCodes.FeatureLimitExceeded, KnownReason)]
    [InlineData(ImportValidationErrorCodes.AllRowsFailed, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceFileInvalid, KnownReason)]
    [InlineData("import.something_unexpected", BackgroundImportFailure.GenericMessage)]
    [InlineData(null, BackgroundImportFailure.GenericMessage)]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_FailureWithACode_ShowsTheReasonOnlyWhenItIsKnownToBeSafe(string? code, string shown)
    {
        var progress = await RunFailedImportAsync((_, _, _) => Task.FromResult(
            ImportResult.CreateFailure("widgets", SupportedFileFormat.GeoJson, KnownReason, errorCode: code)));

        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorMessage.Should().Be(shown);
        progress.ErrorCode.Should().Be(code);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_TargetSchemaRefusedWhenTheJobRuns_ShowsTheSchemaReason()
    {
        var progress = await RunFailedImportAsync((_, _, _) => throw new ImportTargetSchemaRefusedException("TargetSchema"));

        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorCode.Should().Be(ImportValidationErrorCodes.TargetSchemaNotOperational);
        progress.ErrorMessage.Should().Be(ImportTargetSchemaPolicy.NotOperationalSchemaMessage);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_LicenseExpiresMidImport_RecordsFailedTelemetryAndLog()
    {
        using var licenseCts = new CancellationTokenSource();
        var (monitor, jobMetricStatuses) = CreateCapturingMonitor();
        var logger = CreateCapturingLogger();
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CaptureImportActivities(stoppedActivities);

        var importService = new FakeFileImportService(async (_, _, cancellationToken) =>
        {
            await licenseCts.CancelAsync().ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return ImportResult.CreateSuccess("widgets", SupportedFileFormat.GeoJson, featureCount: 1);
        });

        using var jobService = CreateLicenseTestService(
            importService,
            new FakeLicenseOperationPolicy(licenseCts.Token),
            (monitor, logger));
        using var stream = new MemoryStream([0x01]);
        var jobId = await jobService.QueueImportAsync(
            new ImportRequest { FileStream = stream, FileName = "widgets.geojson", TableName = "widgets", TargetSrid = 4326 },
            fileSize: 1);

        var progress = await WaitForTerminalProgressAsync(jobService, jobId);
        await jobService.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));

        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorMessage.Should().Be("license expired");
        jobMetricStatuses.Should().Contain("failed").And.NotContain("cancelled");
        var activity = stoppedActivities.Single(a => Equals(a.GetTagItem("honua.import.job_id"), jobId));
        activity.GetTagItem("honua.import.outcome").Should().Be("failed");
        var entries = ReadLogEntries(logger);
        entries.Should().Contain(e => e.Level == LogLevel.Error && e.EventId.Id == 7424);
        entries.Should().NotContain(e => e.Level == LogLevel.Warning && e.EventId.Id == 7423);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_TransientProgressStoreFaultAfterCommit_RecordsCompletedAndNeverFailed()
    {
        var store = new FaultingProgressStoreHarness();
        var importService = new FakeFileImportService((_, _, _) =>
        {
            store.FailNextGets(1);
            return Task.FromResult(ImportResult.CreateSuccess(
                "widgets", SupportedFileFormat.GeoJson, featureCount: 5,
                physicalTableName: "imp_widgets_5", schema: "imports"));
        });
        using var jobService = CreateService(importService, store.Store);

        using var stream = new MemoryStream([0x01]);
        var jobId = await jobService.QueueImportAsync(
            new ImportRequest { FileStream = stream, FileName = "widgets.geojson", TableName = "widgets", TargetSrid = 4326 },
            fileSize: 1);

        await jobService.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var progress = (await store.Store.GetProgressAsync<ImportProgress>(jobId))!;

        progress.Status.Should().Be(ImportStatus.Completed);
        progress.FeaturesProcessed.Should().Be(5);
        store.WrittenStatuses.Should().NotContain(OperationStatus.Failed);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_ImportThrowsWhileProgressStoreIsDown_StillLogsOriginalException()
    {
        var store = new FaultingProgressStoreHarness();
        var logger = CreateCapturingLogger();
        var rootException = new InvalidOperationException("root import boom");
        var importService = new FakeFileImportService((_, _, _) =>
        {
            store.FailNextGets(int.MaxValue);
            throw rootException;
        });

        using var jobService = CreateServiceWithLogger(importService, store.Store, logger);
        using var stream = new MemoryStream([0x01]);
        await jobService.QueueImportAsync(
            new ImportRequest { FileStream = stream, FileName = "widgets.geojson", TableName = "widgets", TargetSrid = 4326 },
            fileSize: 1);

        await jobService.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var entries = ReadLogEntries(logger);
        entries.Should().Contain(e =>
            e.Level == LogLevel.Error && e.EventId.Id == 7425 && ReferenceEquals(e.Exception, rootException));
        entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 7426);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_CancelledWhileProgressStoreIsDown_StillLogsCancellation()
    {
        var store = new FaultingProgressStoreHarness();
        var logger = CreateCapturingLogger();
        var importService = new FakeFileImportService((_, _, _) =>
        {
            store.FailNextGets(int.MaxValue);
            throw new OperationCanceledException("cancelled");
        });

        using var jobService = CreateServiceWithLogger(importService, store.Store, logger);
        using var stream = new MemoryStream([0x01]);
        await jobService.QueueImportAsync(
            new ImportRequest { FileStream = stream, FileName = "widgets.geojson", TableName = "widgets", TargetSrid = 4326 },
            fileSize: 1);

        await jobService.WhenRunningJobsEndAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var entries = ReadLogEntries(logger);
        entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 7423);
        entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 7426);
    }

    private static UniversalImportJobService CreateServiceWithLogger(
        IFileImportService importService,
        IUniversalProgressStore progressStore,
        ILogger<UniversalImportJobService> logger)
    {
        var services = new ServiceCollection();
        services.AddSingleton(importService);
        var provider = services.BuildServiceProvider();
        return new UniversalImportJobService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            progressStore,
            new NoopPerformanceMonitor(),
            logger);
    }

    private static ActivityListener CaptureImportActivities(ConcurrentBag<Activity> stoppedActivities)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Honua.Import.Jobs",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = stoppedActivities.Add,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static UniversalImportJobService CreateLicenseTestService(
        IFileImportService importService,
        ILicenseOperationPolicy licensePolicy,
        (IPerformanceMonitor Monitor, ILogger<UniversalImportJobService> Logger) observability)
    {
        var services = new ServiceCollection();
        services.AddSingleton(importService);
        var provider = services.BuildServiceProvider();
        return new UniversalImportJobService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ComparingInMemoryProgressStore(),
            observability.Monitor,
            observability.Logger,
            licensePolicy);
    }

    private static async Task<ImportProgress> RunFailedImportAsync(
        Func<ImportRequest, IProgress<ImportProgress>?, CancellationToken, Task<ImportResult>> import)
    {
        using var jobService = CreateService(new FakeFileImportService(import), new ComparingInMemoryProgressStore());
        using var stream = new MemoryStream([0x01]);
        var jobId = await jobService.QueueImportAsync(
            new ImportRequest { FileStream = stream, FileName = "widgets.geojson", TableName = "widgets", TargetSrid = 4326 },
            fileSize: 1);
        return await WaitForTerminalProgressAsync(jobService, jobId);
    }

    private static ILogger<UniversalImportJobService> CreateCapturingLogger()
    {
        var logger = Substitute.For<ILogger<UniversalImportJobService>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static IReadOnlyList<(LogLevel Level, EventId EventId, Exception? Exception)> ReadLogEntries(
        ILogger<UniversalImportJobService> logger)
        => logger.ReceivedCalls()
            .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(static call =>
            {
                var args = call.GetArguments();
                return ((LogLevel)args[0]!, (EventId)args[1]!, args[3] as Exception);
            })
            .ToArray();

    private static (IPerformanceMonitor Monitor, ConcurrentQueue<string> JobMetricStatuses) CreateCapturingMonitor()
    {
        var statuses = new ConcurrentQueue<string>();
        var monitor = Substitute.For<IPerformanceMonitor>();
        monitor.StartOperation(Arg.Any<string>()).Returns(_ => Substitute.For<IOperationScope>());
        monitor.When(m => m.RecordCounter(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<IDictionary<string, string>?>()))
            .Do(call =>
            {
                if (call.ArgAt<string>(0) == "honua_import_jobs_total"
                    && call.ArgAt<IDictionary<string, string>?>(2) is { } tags
                    && tags.TryGetValue("status", out var status))
                {
                    statuses.Enqueue(status);
                }
            });
        return (monitor, statuses);
    }

    private sealed class FakeLicenseOperationPolicy(CancellationToken cancellationToken) : ILicenseOperationPolicy
    {
        public bool IsBlocked => cancellationToken.IsCancellationRequested;
        public bool InGracePeriod => false;
        public DateTimeOffset? GraceDeadline => null;
        public CancellationToken OperationCancellation => cancellationToken;
    }

    private sealed class FaultingProgressStoreHarness
    {
        private readonly ComparingInMemoryProgressStore _inner = new();
        private int _failRemainingGets;

        public FaultingProgressStoreHarness()
        {
            Store = Substitute.For<IUniversalProgressStore>();
            Store.SetProgressAsync(Arg.Any<string>(), Arg.Any<IOperationProgress>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var progress = call.ArgAt<IOperationProgress>(1);
                    WrittenStatuses.Enqueue(progress.Status);
                    return _inner.SetProgressAsync(call.ArgAt<string>(0), progress, call.ArgAt<TimeSpan?>(2), call.ArgAt<CancellationToken>(3));
                });
            Store.TrySetProgressAsync(Arg.Any<OperationProgressWrite>(), Arg.Any<OperationStatus>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var write = call.ArgAt<OperationProgressWrite>(0);
                    WrittenStatuses.Enqueue(write.Progress.Status);
                    return _inner.TrySetProgressAsync(write, call.ArgAt<OperationStatus>(1), call.ArgAt<CancellationToken>(2));
                });
            Store.GetProgressAsync<ImportProgress>(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    if (Interlocked.Decrement(ref _failRemainingGets) >= 0)
                    {
                        throw new IOException("progress store unavailable");
                    }

                    return _inner.GetProgressAsync<ImportProgress>(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1));
                });
        }

        public IUniversalProgressStore Store { get; }

        public ConcurrentQueue<OperationStatus> WrittenStatuses { get; } = new();

        public void FailNextGets(int count) => Volatile.Write(ref _failRemainingGets, count);
    }
}
