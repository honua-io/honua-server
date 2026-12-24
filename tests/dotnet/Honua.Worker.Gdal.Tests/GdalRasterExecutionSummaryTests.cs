// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalRasterExecutionSummaryTests : IDisposable
{
    private const string ProcessId = "raster.test.summary";
    private const string SourceKey = "gp/outputs/earlier/a1/output/source.tif";
    private const long OutputLength = RasterOutputContract.MaximumInlinePayloadBytes + 1;

    private readonly string _scratch = Directory.CreateTempSubdirectory("honua-raster-summary-").FullName;
    private readonly GdalArtifactPublisherTests.InMemoryOutputObjectStore _store = new();

    private delegate Task<JobExecutionResult> RasterWork(
        ExecutionJobRecord job, IJobExecutionContext context, CancellationToken cancellationToken);

    public void Dispose() => Directory.Delete(_scratch, recursive: true);

    [UnitTest]
    public async Task StagedInputAndOutput_FillEstimateAndActual()
    {
        var job = JobWithStagedSource(sourceLength: 4096) with
        {
            AttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-30),
            ClaimedAt = DateTimeOffset.UtcNow.AddSeconds(-10),
        };

        var summary = await RunAsync(job, PublishOutputAsync);

        summary.Outcome.Should().Be(RasterTelemetryOutcome.Succeeded);
        summary.FailureClass.Should().BeNull();
        summary.InputResidencies.Should().Equal(RasterInputResidency.StagedArtifact);
        summary.Estimate.Should().BeEquivalentTo(new RasterExecutionEstimateSummary
        {
            SourceCount = 1,
            BandCount = 3,
            InputCells = 64 * 32,
            DecodedBytes = 64 * 32 * 3 * 2,
            ExpectedScratchBytes = 4096 + (64 * 32 * 3 * 2),
            UsesMeasuredInput = false,
        });
        summary.Actual.ArtifactReadBytes.Should().Be(4096);
        summary.Actual.ArtifactWriteBytes.Should().Be(OutputLength);
        summary.Actual.OutputBytes.Should().Be(OutputLength);
        summary.Actual.ArtifactReadRequestCount.Should().Be(2, "a protected read takes a lease and then opens the object");
        summary.Actual.ArtifactWriteRequestCount.Should().Be(1);
        summary.Actual.ArtifactRequestCount.Should().Be(3);
        summary.Actual.CacheBypassCount.Should().Be(1, "the worker fetches every staged input");
        summary.Actual.CacheHitCount.Should().BeNull();
        summary.Actual.QueueSeconds.Should().BeApproximately(20, 1);
        summary.Actual.StartSeconds.Should().BeInRange(9, 60);
        summary.Actual.PublicationSeconds.Should().BeGreaterThan(0);
        summary.Actual.RegistrationSeconds.Should().NotBeNull();
        summary.Actual.RunSeconds.Should().BeGreaterThan(0);
    }

    [UnitTest]
    public async Task RetriedAttempt_ReportsNoQueueTime()
    {
        var job = GdalJobFactory.Job(ProcessId) with { AttemptCount = 2, ClaimedAt = DateTimeOffset.UtcNow };

        var summary = await RunAsync(job, Succeed);

        summary.Actual.QueueSeconds.Should().BeNull();
        summary.Actual.StartSeconds.Should().NotBeNull();
    }

    [UnitTest]
    public async Task UnobservedValues_StayNullInsteadOfZero()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), Succeed);

        summary.Estimate.SourceCount.Should().Be(0);
        summary.Estimate.InputCells.Should().BeNull();
        summary.Actual.Should().BeEquivalentTo(
            new RasterExecutionActualSummary { RunSeconds = summary.Actual.RunSeconds });
    }

    [UnitTest]
    public async Task AdmittedInput_SuppliesActualCellsAndTheMissingEstimate()
    {
        const string gdalInfo =
            """{"driverShortName":"GTiff","size":[100,50],"bands":[{"type":"Byte","block":[100,1]},{"type":"Byte","block":[100,1]}]}""";
        var runner = new FakeGdalCommandRunner((_, _, _) => new GdalCommandResult { ExitCode = 0, StandardOutput = gdalInfo });

        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), async (_, _, cancellationToken) =>
        {
            var probe = await new RasterProbeSession(runner, _scratch, new GdalWorkerOptions())
                .VerifyPathAsync("input.tif", expectedETag: null, cancellationToken);
            probe.IsAdmitted.Should().BeTrue();
            return JobExecutionResult.Succeeded();
        });

        summary.Actual.InputCells.Should().Be(5000);
        summary.Actual.DecodedBytes.Should().Be(10_000);
        summary.Estimate.SourceCount.Should().Be(1);
        summary.Estimate.BandCount.Should().Be(2);
        summary.Estimate.InputCells.Should().Be(5000);
        summary.Estimate.UsesMeasuredInput.Should().BeTrue();
    }

    [UnitTest]
    public async Task NativeTool_ReportsPeakMemoryAndScratch()
    {
        var job = GdalJobFactory.Job(ProcessId);
        var workspace = GdalScratch.CreateWorkspace(_scratch, job.OperationId);

        var summary = await RunAsync(job, (_, _, cancellationToken) => RunShellAsync(
            workspace, "head -c 300000 /dev/zero > big.tmp; sleep 1; rm big.tmp", cancellationToken));

        summary.Actual.PeakRssBytes.Should().BeGreaterThan(100_000);
        summary.Actual.PeakScratchBytes.Should().BeGreaterOrEqualTo(300_000);
    }

    [UnitTheory]
    [InlineData("echo 'ERROR 1: write failed: No space left on device' >&2; exit 1", RasterTelemetryFailureClass.ScratchCapacity, "scratch-exhausted")]
    [InlineData("echo 'ERROR 1: Free disk space available is 4096 bytes, whereas 1073741824 are at least necessary.' >&2; exit 1", RasterTelemetryFailureClass.ScratchCapacity, "scratch-exhausted")]
    [InlineData("echo 'ERROR 11: HTTP response code: 503' >&2; exit 1", RasterTelemetryFailureClass.ArtifactStorage, "remote-read-failed")]
    [InlineData("echo 'ERROR 15: InvalidCredentials: No valid credentials found' >&2; exit 1", RasterTelemetryFailureClass.ArtifactStorage, "remote-read-failed")]
    [InlineData("echo 'ERROR 1: CURL error: Could not resolve host' >&2; exit 1", RasterTelemetryFailureClass.ArtifactStorage, "remote-read-failed")]
    [InlineData("echo 'ERROR 2: Out of memory allocating 9 bytes' >&2; exit 1", RasterTelemetryFailureClass.MemoryCapacity, "memory-exhausted")]
    [InlineData("kill -9 $$", RasterTelemetryFailureClass.MemoryCapacity, "tool-killed")]
    [InlineData("echo 'ERROR 6: unsupported' >&2; exit 1", RasterTelemetryFailureClass.Algorithm, "tool-failed")]
    public async Task FailedTool_IsClassifiedByWhatStoppedIt(
        string script, RasterTelemetryFailureClass expectedClass, string expectedReason)
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), (_, _, cancellationToken) =>
            RunShellAsync(_scratch, script, cancellationToken));

        summary.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        summary.FailureClass.Should().Be(expectedClass);
        summary.ReasonCode.Should().Be(expectedReason);
    }

    [UnitTest]
    public async Task ToolPastItsTimeLimit_IsATimeLimitFailure()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), async (_, _, cancellationToken) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(200));
            try
            {
                return await RunShellAsync(_scratch, "sleep 20", timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return JobExecutionResult.Failed("sh timed out.");
            }
        });

        summary.Outcome.Should().Be(RasterTelemetryOutcome.TimedOut);
        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.TimeLimit);
        summary.ReasonCode.Should().Be("tool-time-limit");
    }

    [UnitTheory]
    [InlineData(true, RasterTelemetryOutcome.TimedOut, "job-time-limit")]
    [InlineData(false, RasterTelemetryOutcome.Cancelled, "interrupted")]
    public async Task InterruptedJob_IsATimeLimitFailureOnlyWhenItsTimeRanOut(
        bool timeLimitReached, RasterTelemetryOutcome expectedOutcome, string expectedReason)
    {
        using var interruption = new CancellationTokenSource();
        var job = GdalJobFactory.Job(ProcessId);
        _context = new RecordingJobExecutionContext(job.OperationId);
        var dispatcher = CreateDispatcher(async (_, _, cancellationToken) =>
        {
            _context.JobTimeLimitReached = timeLimitReached;
            await interruption.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return JobExecutionResult.Succeeded();
        }, _store);

        var act = () => dispatcher.ExecuteAsync(job, _context, interruption.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var summary = _context.RasterExecutions.Should().ContainSingle().Subject;
        summary.Outcome.Should().Be(expectedOutcome);
        summary.ReasonCode.Should().Be(expectedReason);
        summary.FailureClass.Should().Be(timeLimitReached ? RasterTelemetryFailureClass.TimeLimit : null);
    }

    [UnitTest]
    public async Task ZonalJob_ReportsNoOutputGridOfASingleZone()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), (_, _, _) =>
        {
            RasterExecutionRecorder.Current!.ObserveZones(3);
            RasterExecutionRecorder.Current!.ObservePlannedOutput(100);
            return Task.FromResult(JobExecutionResult.Succeeded());
        });

        summary.Estimate.ZoneCount.Should().Be(3);
        summary.Estimate.OutputCells.Should().BeNull();
    }

    [UnitTest]
    public async Task ToolFailureTheExecutorRecoveredFrom_IsNotAFailure()
    {
        var summary = await RunAsync(GdalJobFactory.Job(ProcessId), async (_, _, cancellationToken) =>
        {
            await RunShellAsync(_scratch, "exit 1", cancellationToken);
            return JobExecutionResult.Succeeded();
        });

        summary.Outcome.Should().Be(RasterTelemetryOutcome.Succeeded);
        summary.FailureClass.Should().BeNull();
    }

    [UnitTest]
    public async Task RejectedInput_IsAnInputFailure()
    {
        var summary = await RunAsync(
            GdalJobFactory.Job(ProcessId),
            (_, _, _) => Task.FromResult(JobExecutionResult.InvalidInput("bad cell size")));

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.Input);
        summary.ReasonCode.Should().Be("input-invalid");
    }

    [UnitTest]
    public async Task FullScratchDuringPublication_IsAScratchFailure()
    {
        const int noSpaceLeft = 28;
        var act = () => RunAsync(
            GdalJobFactory.Job(ProcessId),
            (_, _, _) => throw new IOException("No space left on device", noSpaceLeft));

        var summary = await RunFailingAsync<IOException>(act);

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.ScratchCapacity);
    }

    [UnitTest]
    public async Task ArtifactStoreFault_IsAStorageFailureWithAFailedRequest()
    {
        var brokenStore = Substitute.For<IGeoprocessingOutputObjectStore>();
        brokenStore.StoreReference.Returns("gp-outputs");
        brokenStore.WriteAsync(default!, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new HttpRequestException("https://private-bucket.example/secret-key"));

        var summary = await RunFailingAsync<HttpRequestException>(
            () => RunAsync(GdalJobFactory.Job(ProcessId), PublishOutputAsync, brokenStore));

        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.ArtifactStorage);
        summary.ReasonCode.Should().Be("artifact-store-failed");
        summary.Actual.ArtifactWriteRequestCount.Should().Be(1);
        summary.Actual.ArtifactWriteFailureCount.Should().Be(1);
        RasterExecutionTelemetryJson.Serialize(summary).Should().NotContain("private-bucket").And.NotContain("secret-key");
    }

    [UnitTest]
    public async Task UnsupportedProcess_IsRecordedAsRefused()
    {
        var context = new RecordingJobExecutionContext("job-unsupported");

        await CreateDispatcher(Succeed, _store).ExecuteAsync(GdalJobFactory.Job("raster.unknown"), context, default);

        var summary = context.RasterExecutions.Should().ContainSingle().Subject;
        summary.Outcome.Should().Be(RasterTelemetryOutcome.Refused);
        summary.Admission.Should().Be(RasterTelemetryAdmissionClass.Capability);
        summary.ReasonCode.Should().Be("process-unsupported");
    }

    [UnitTest]
    public async Task RunSpan_CoversTheWorkAndLinksToTheSubmittingRequest()
    {
        using var submission = new Activity("submit").SetIdFormat(ActivityIdFormat.W3C).Start();
        var job = GdalJobFactory.Job(ProcessId);
        job = job with { Audit = job.Audit with { TraceParent = submission.Id } };
        submission.Stop();
        Activity? stopped = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RasterExecutionMetrics.MeterName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Links.Any(link => link.Context.TraceId == submission.TraceId))
                {
                    stopped = activity;
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await RunAsync(job, async (_, _, cancellationToken) =>
        {
            Activity.Current!.OperationName.Should().Be(RasterExecutionTelemetry.Activities.Run);
            await Task.Delay(50, cancellationToken);
            return JobExecutionResult.Succeeded();
        });

        stopped.Should().NotBeNull();
        stopped!.TraceId.Should().NotBe(submission.TraceId);
        stopped.Duration.Should().BeGreaterThan(TimeSpan.FromMilliseconds(40));
        stopped.GetTagItem(RasterExecutionTelemetry.TraceAttributes.Outcome).Should().Be("succeeded");
    }

    private RecordingJobExecutionContext _context = new("job-not-run");

    private async Task<RasterExecutionTelemetrySummary> RunAsync(
        ExecutionJobRecord job, RasterWork work, IGeoprocessingOutputObjectStore? store = null)
    {
        _context = new RecordingJobExecutionContext(job.OperationId);
        await CreateDispatcher(work, store ?? _store).ExecuteAsync(job, _context, CancellationToken.None);
        return _context.RasterExecutions.Should().ContainSingle().Subject;
    }

    private async Task<RasterExecutionTelemetrySummary> RunFailingAsync<TException>(
        Func<Task<RasterExecutionTelemetrySummary>> run)
        where TException : Exception
    {
        await run.Should().ThrowAsync<TException>();
        return _context.RasterExecutions.Should().ContainSingle().Subject;
    }

    private GdalDispatchJobExecutor CreateDispatcher(RasterWork work, IGeoprocessingOutputObjectStore store)
        => new(
            [new DelegatingProcessExecutor(work)],
            NullLogger<GdalDispatchJobExecutor>.Instance,
            store,
            GdalJobFactory.StagingOptions(),
            workerOptions: GdalJobFactory.Options(_scratch));

    private static Task<JobExecutionResult> Succeed(
        ExecutionJobRecord job, IJobExecutionContext context, CancellationToken cancellationToken)
        => Task.FromResult(JobExecutionResult.Succeeded());

    private async Task<JobExecutionResult> PublishOutputAsync(
        ExecutionJobRecord job, IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var output = Path.Join(_scratch, "result.bin");
        await File.WriteAllBytesAsync(output, new byte[OutputLength], cancellationToken);
        var error = await GdalArtifactPublisher.PublishFileAsync(
            context, new GdalWorkerOptions(), NullLogger.Instance, job.OperationId, output,
            "application/octet-stream", "Test output", cancellationToken);
        error.Should().BeNull();
        return JobExecutionResult.Succeeded();
    }

    private static async Task<JobExecutionResult> RunShellAsync(
        string workspace, string script, CancellationToken cancellationToken)
    {
        var runner = new ProcessGdalCommandRunner(
            Microsoft.Extensions.Options.Options.Create(new GdalHardeningOptions()),
            Microsoft.Extensions.Options.Options.Create(new AwsS3Options()),
            Microsoft.Extensions.Options.Options.Create(new AzureBlobOptions()),
            NullLogger<ProcessGdalCommandRunner>.Instance);
        var result = await runner.RunAsync("sh", ["-c", script], workspace, cancellationToken);
        return result.Succeeded ? JobExecutionResult.Succeeded() : JobExecutionResult.Failed("sh failed");
    }

    private ExecutionJobRecord JobWithStagedSource(int sourceLength)
    {
        var bytes = new byte[sourceLength];
        _store.Objects[SourceKey] = bytes;
        var checksum = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var source = new StagedArtifactRasterSourceDescriptor
        {
            ArtifactReference = "earlier:artifact:1",
            Provider = CloudStorageProvider.Local,
            StoreReference = _store.StoreReference,
            ObjectKey = SourceKey,
            Version = "sha256:" + checksum,
            Content = new RasterContentIdentity
            {
                SizeBytes = bytes.Length,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", checksum),
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = "tenant:test",
                AuthorizationSnapshotReference = "workflow:test:submitter",
            },
            DeclaredDimensions = new RasterSourceDimensions(64, 32, 3, 16),
        };
        var job = GdalJobFactory.Job(ProcessId);
        var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal)
        {
            [GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(source),
        };
        return job with { Spec = job.Spec with { Parameters = parameters } };
    }

    private sealed class DelegatingProcessExecutor(RasterWork work) : IProcessExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

        public IReadOnlySet<string> ProcessIds { get; } = new HashSet<string>(StringComparer.Ordinal) { ProcessId };

        public Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job, IJobExecutionContext context, CancellationToken cancellationToken)
            => work(job, context, cancellationToken);
    }
}
