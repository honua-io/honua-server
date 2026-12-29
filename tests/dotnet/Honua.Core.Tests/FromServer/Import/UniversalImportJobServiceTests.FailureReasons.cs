// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
        var monitor = new RecordingPerformanceMonitor();
        var logger = new RecordingLogger<UniversalImportJobService>();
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
        monitor.JobMetricStatuses.Should().Contain("failed").And.NotContain("cancelled");
        var activity = stoppedActivities.Single(a => Equals(a.GetTagItem("honua.import.job_id"), jobId));
        activity.GetTagItem("honua.import.outcome").Should().Be("failed");
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.EventId.Id == 7424);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning && e.EventId.Id == 7423);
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

    private sealed class FakeLicenseOperationPolicy(CancellationToken cancellationToken) : ILicenseOperationPolicy
    {
        public bool IsBlocked => cancellationToken.IsCancellationRequested;
        public bool InGracePeriod => false;
        public DateTimeOffset? GraceDeadline => null;
        public CancellationToken OperationCancellation => cancellationToken;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, EventId EventId, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, eventId, exception));
    }

    private sealed class RecordingPerformanceMonitor : IPerformanceMonitor
    {
        public ConcurrentQueue<string> JobMetricStatuses { get; } = new();

        public void RecordDatabaseQuery(string queryType, string layerId, TimeSpan duration, int recordCount) { }
        public void RecordHttpRequest(HttpRequestMetric metric) { }
        public void RecordActiveHttpRequestDelta(int delta) { }
        public void RecordMemoryUsage(long allocatedBytes, int gen0Collections, int gen1Collections, int gen2Collections) { }
        public void RecordCacheMetrics(string cacheType, string operation) { }
        public void RecordTransactionDuration(TimeSpan duration, int operationCount, bool wasCommitted) { }
        public IOperationScope StartOperation(string operationName) => new NoopScope();

        public void RecordCounter(string name, long value, IDictionary<string, string>? tags = null)
        {
            if (name == "honua_import_jobs_total" && tags is not null && tags.TryGetValue("status", out var status))
            {
                JobMetricStatuses.Enqueue(status);
            }
        }

        public void RecordHistogram(string name, double value, IDictionary<string, string>? tags = null) { }
        public void RecordHistogram(string name, double value, TagList tags) { }
        public void RecordGeospatialOperation(string operationType, TimeSpan duration, int coordinateCount, int? fromSrid = null, int? toSrid = null) { }
        public void RecordMemoryPressure(double memoryPressurePercent, long allocatedMB, long availableMB) { }
        public void RecordCacheLatency(string cacheType, string operation, TimeSpan duration, bool success = true) { }
        public void RecordErrorWithContext(string errorType, string operation, IDictionary<string, object>? context, Exception? exception = null) { }

        private sealed class NoopScope : IOperationScope
        {
            public IOperationScope WithTag(string key, string value) => this;
            public void Dispose() { }
        }
    }
}
