// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Worker.Gdal.Tests;

public sealed class GdalScratchAttemptTests
{
    private const string ScratchSuite = "gdal-scratch-attempts";
    private const string ProcessId = "test.staged-input";
    private const string ObjectKey = "gp/outputs/job-1/a1/output/result.tif";

    [UnitTest]
    public async Task Dispatcher_OverlappingAndRetriedAttempts_UseIsolatedScratchWorkspaces()
    {
        var scratch = GdalCli.NewScratch(ScratchSuite);
        var bytes = TiffHeaderBuilder.Classic(width: 4, height: 4, bands: 1, bits: 8, littleEndian: true);
        var attempt1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttempt1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspaces = new ConcurrentBag<string>();
        var dispatcher = CreateDispatcher(scratch, bytes, RecordWorkspaceAsync(workspaces, attempt1Entered, releaseAttempt1));
        var attempt1Job = StagedJob(bytes, attemptCount: 1);
        var attempt2Job = attempt1Job with { AttemptCount = 2 };

        try
        {
            await SeedLeftoverAttemptAsync(scratch, attempt1Job.OperationId, bytes);
            var task1 = dispatcher.ExecuteAsync(attempt1Job, new RecordingJobExecutionContext(attempt1Job.OperationId), default);
            await attempt1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result2 = await dispatcher.ExecuteAsync(attempt2Job, new RecordingJobExecutionContext(attempt2Job.OperationId), default);
            releaseAttempt1.SetResult();
            var result1 = await task1;

            result1.Status.Should().Be(ExecutionJobStatus.Succeeded, result1.ErrorMessage);
            result2.Status.Should().Be(ExecutionJobStatus.Succeeded, result2.ErrorMessage);
            workspaces.Distinct(StringComparer.Ordinal).Should().HaveCount(2);
            workspaces.Should().OnlyContain(workspace => !Directory.Exists(workspace));
            Directory.Exists(Path.Join(scratch, attempt1Job.OperationId)).Should().BeTrue("leftover attempt-0 dir is untouched");
        }
        finally
        {
            releaseAttempt1.TrySetResult();
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static Func<string, ExecutionJobRecord, CancellationToken, Task> RecordWorkspaceAsync(
        ConcurrentBag<string> workspaces,
        TaskCompletionSource attempt1Entered,
        TaskCompletionSource releaseAttempt1)
        => async (workspace, job, ct) =>
        {
            workspaces.Add(workspace);
            if (job.AttemptCount == 1)
            {
                attempt1Entered.SetResult();
                await releaseAttempt1.Task.WaitAsync(ct);
            }
            else
            {
                File.Exists(Path.Join(workspace, "source-0.tif")).Should().BeTrue();
            }
        };

    private static async Task SeedLeftoverAttemptAsync(string scratch, string operationId, byte[] bytes)
    {
        var leftoverDir = Path.Join(scratch, operationId, "attempt-0-deadbeef");
        Directory.CreateDirectory(leftoverDir);
        await File.WriteAllBytesAsync(Path.Join(leftoverDir, "source-0.tif"), bytes);
    }

    [UnitTest]
    public void BeginAttempt_RejectsDotSegments()
    {
        var actDot = () => GdalScratch.BeginAttempt(".", 1);
        var actDotDot = () => GdalScratch.BeginAttempt("..", 1);

        actDot.Should().Throw<InvalidOperationException>();
        actDotDot.Should().Throw<InvalidOperationException>();
    }

    private static GdalDispatchJobExecutor CreateDispatcher(
        string scratch,
        byte[] bytes,
        Func<string, ExecutionJobRecord, CancellationToken, Task> onExecute)
    {
        var store = new GdalArtifactPublisherTests.InMemoryOutputObjectStore();
        store.Objects[ObjectKey] = bytes;
        var handler = new GatedWorkspaceProcessExecutor(ProcessId, scratch, onExecute);
        return new GdalDispatchJobExecutor(
            [handler],
            NullLogger<GdalDispatchJobExecutor>.Instance,
            store,
            GdalJobFactory.StagingOptions(),
            workerOptions: GdalJobFactory.Options(scratch));
    }

    private static ExecutionJobRecord StagedJob(byte[] bytes, int attemptCount)
    {
        var checksum = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var descriptor = new StagedArtifactRasterSourceDescriptor
        {
            ArtifactReference = "job-1:artifact:1",
            Provider = CloudStorageProvider.Local,
            StoreReference = "gp-outputs",
            ObjectKey = ObjectKey,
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
            DeclaredDimensions = new RasterSourceDimensions(4, 4, 1, 8),
        };
        var original = GdalJobFactory.Job(ProcessId);
        var parameters = original.Spec.Parameters.ToDictionary(pair => pair.Key, pair => pair.Value);
        parameters[GdalWorkerParameterKeys.StepRasterSourcePrefix + "source"] = RasterSourceJson.Serialize(descriptor);
        return original with
        {
            AttemptCount = attemptCount,
            Spec = original.Spec with { Parameters = parameters }
        };
    }

    private sealed class GatedWorkspaceProcessExecutor(
        string processId,
        string scratchRoot,
        Func<string, ExecutionJobRecord, CancellationToken, Task> onExecute) : IProcessExecutor
    {
        public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;
        public IReadOnlySet<string> AcceptedRuntimeProfiles { get; } =
            new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };
        public IReadOnlySet<string> ProcessIds { get; } =
            new HashSet<string>(StringComparer.Ordinal) { processId };

        public async Task<JobExecutionResult> ExecuteAsync(
            ExecutionJobRecord job,
            IJobExecutionContext context,
            CancellationToken cancellationToken)
        {
            var workspace = GdalScratch.CreateWorkspace(scratchRoot, job.OperationId);
            await onExecute(workspace, job, cancellationToken);
            GdalScratch.TryCleanup(workspace, NullLogger<GatedWorkspaceProcessExecutor>.Instance);
            return JobExecutionResult.Succeeded();
        }
    }
}
