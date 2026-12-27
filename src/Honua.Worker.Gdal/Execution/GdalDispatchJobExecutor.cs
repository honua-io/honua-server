// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Diagnostics;
using System.Security.Cryptography;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class GdalDispatchJobExecutor : IJobExecutor
{
    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    private readonly FrozenDictionary<string, IProcessExecutor> _handlers;
    private readonly ILogger<GdalDispatchJobExecutor> _logger;
    private readonly Honua.Core.Features.Geoprocessing.Abstractions.IGeoprocessingOutputObjectStore? _outputStore;
    private readonly Microsoft.Extensions.Options.IOptionsMonitor<Honua.Core.Features.Geoprocessing.Domain.GeoprocessingOutputStagingOptions>? _stagingOptions;
    private readonly Microsoft.Extensions.Options.IOptionsMonitor<GdalWorkerOptions>? _workerOptions;

    public GdalDispatchJobExecutor(
        IEnumerable<IProcessExecutor> executors,
        ILogger<GdalDispatchJobExecutor> logger,
        Honua.Core.Features.Geoprocessing.Abstractions.IGeoprocessingOutputObjectStore? outputStore = null,
        Microsoft.Extensions.Options.IOptionsMonitor<Honua.Core.Features.Geoprocessing.Domain.GeoprocessingOutputStagingOptions>? stagingOptions = null,
        Microsoft.Extensions.Options.IOptionsMonitor<GdalWorkerOptions>? workerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(executors);
        ArgumentNullException.ThrowIfNull(logger);

        _handlers = ProcessExecutorRouteTable.Build(executors);
        _logger = logger;
        _outputStore = outputStore;
        _stagingOptions = stagingOptions;
        _workerOptions = workerOptions;
    }

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public IReadOnlySet<string> AcceptedRuntimeProfiles => NativeProfileSet;

    public IReadOnlyCollection<string> SupportedProcessIds => _handlers.Keys;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var recorder = RasterExecutionRecorder.Begin(job);
        context = new MeasuredJobExecutionContext(context);
        var (handler, refusal) = SelectHandler(job);
        if (refusal is not null)
        {
            var refused = RasterExecutionOutcome.Refused(RasterTelemetryAdmissionClass.Capability, refusal.ReasonCode);
            await TryReportAsync(context, new DispatchReport(recorder, refused, Run: null)).ConfigureAwait(false);
            return refusal.Result;
        }

        var staging = _stagingOptions?.CurrentValue;
        if (_outputStore is not null && staging is { Enabled: true })
        {
            context = new GdalStagedOutputContext(context, job, _outputStore, staging);
        }

        return await RunWithTelemetryAsync(new DispatchTarget(job, handler!, recorder), context, cancellationToken)
            .ConfigureAwait(false);
    }

    private (IProcessExecutor? Handler, DispatchRefusal? Refusal) SelectHandler(ExecutionJobRecord job)
    {
        var processId = GdalJobInputReader.ResolveProcessId(job.Spec.Parameters);
        if (string.IsNullOrWhiteSpace(processId) || !_handlers.TryGetValue(processId, out var handler))
        {
            var supported = string.Join(", ", _handlers.Keys.OrderBy(id => id, StringComparer.Ordinal));
            Log.UnsupportedProcessId(_logger, job.OperationId, processId ?? "<none>");
            return (null, new DispatchRefusal("process-unsupported", JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not supported by the GDAL worker runtime. " +
                $"Supported ids: {supported}.")));
        }

        // The native worker has no workspace lifecycle provider. Reject old queued
        // or directly authored controls before hydration/execution rather than
        // reporting success while silently omitting their output/overwrite contract.
        if (job.Spec.Parameters.ContainsKey(GdalWorkerParameterKeys.GPServerWorkspace)
            || job.Spec.Parameters.ContainsKey(GdalWorkerParameterKeys.GPServerOverwriteOutput))
        {
            return (null, new DispatchRefusal("workspace-controls-unsupported", JobExecutionResult.Failed(
                "env:workspace and env:overwriteOutput are not supported by the native GDAL worker runtime.") with
            { IsRetryable = false }));
        }

        return (handler, null);
    }

    private async Task<JobExecutionResult> RunWithTelemetryAsync(
        DispatchTarget target,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        using var run = GdalRasterExecutionTelemetry.StartRun(target.Job);
        using var scratchAttempt = GdalScratch.BeginAttempt(target.Job.OperationId, target.Job.AttemptCount);
        var recorder = target.Recorder;
        var hydratedWorkspace = default(string);
        var outcome = RasterFailureClassifier.Cancelled();
        try
        {
            var hydration = await TryHydrateStagedRasterSourcesAsync(target.Job, cancellationToken).ConfigureAwait(false);
            hydratedWorkspace = hydration.Workspace;
            if (hydration.Failure is not null)
            {
                outcome = RasterFailureClassifier.ClassifyUnusableStagedInput(recorder);
                return JobExecutionResult.Failed(hydration.Failure);
            }

            var result = await target.Handler.ExecuteAsync(hydration.Job, context, cancellationToken).ConfigureAwait(false);
            outcome = RasterFailureClassifier.ClassifyResult(result, recorder);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            outcome = RasterFailureClassifier.ClassifyException(ex, recorder);
            throw;
        }
        finally
        {
            if (hydratedWorkspace is not null)
            {
                GdalScratch.TryCleanup(hydratedWorkspace, _logger);
            }

            outcome = RasterFailureClassifier.ExplainInterruption(outcome, context);
            await TryReportAsync(context, new DispatchReport(recorder, outcome, run)).ConfigureAwait(false);
        }
    }

    // Nothing that goes wrong while measuring may replace the result of the job.
    private async Task TryReportAsync(IJobExecutionContext context, DispatchReport report)
    {
        try
        {
            var summary = report.Recorder.Complete(report.Outcome);
            GdalRasterExecutionTelemetry.Describe(report.Run, summary);
            await GdalRasterExecutionTelemetry.EmitAsync(context, summary, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.TelemetryEmitFailed(_logger, context.OperationId, ex);
        }
    }

    private sealed record DispatchTarget(ExecutionJobRecord Job, IProcessExecutor Handler, RasterExecutionRecorder Recorder);

    private sealed record DispatchReport(RasterExecutionRecorder Recorder, RasterExecutionOutcome Outcome, Activity? Run);

    private sealed record DispatchRefusal(string ReasonCode, JobExecutionResult Result);

    private async Task<StagedRasterHydration> TryHydrateStagedRasterSourcesAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        List<(string ParameterKey, StagedArtifactRasterSourceDescriptor Descriptor)>? stagedSources = null;
        foreach (var (key, value) in job.Spec.Parameters)
        {
            if (!key.StartsWith(GdalWorkerParameterKeys.StepRasterSourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                if (RasterSourceJson.Deserialize(value) is StagedArtifactRasterSourceDescriptor staged)
                {
                    stagedSources ??= [];
                    stagedSources.Add((key, staged));
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // The executor's canonical reader shapes invalid-descriptor errors.
            }
        }

        if (stagedSources is null)
        {
            return new StagedRasterHydration(job, null, null);
        }

        var staging = _stagingOptions?.CurrentValue;
        if (_outputStore is null || _workerOptions is null || staging is not { Enabled: true })
        {
            return new StagedRasterHydration(
                job,
                null,
                "Staged raster inputs require enabled output staging and the matching output store on the GDAL worker.");
        }

        var options = _workerOptions.CurrentValue;
        // Process executors use this same operation-scoped workspace. Keeping hydrated inputs
        // inside it makes them visible to DockerGdalCommandRunner, which bind-mounts precisely
        // this directory at the identical absolute path.
        var workspace = GdalScratch.CreateWorkspace(options.ScratchRoot, job.OperationId);
        try
        {
            var parameters = new Dictionary<string, string>(job.Spec.Parameters, StringComparer.Ordinal);
            for (var index = 0; index < stagedSources.Count; index++)
            {
                var (parameterKey, staged) = stagedSources[index];
                var validation = RasterSourceDescriptorValidator.Validate(
                    staged,
                    cancellationToken: cancellationToken);
                if (!validation.IsValid)
                {
                    var failure = validation.Errors[0];
                    return new StagedRasterHydration(
                        job,
                        workspace,
                        $"Staged raster input is invalid ({failure.Code}): {failure.Message}");
                }

                if (staged.Provider is not { } provider
                    || staged.StoreReference is not { } storeReference
                    || staged.ObjectKey is not { } objectKey
                    || provider != _outputStore.Provider
                    || !string.Equals(storeReference, _outputStore.StoreReference, StringComparison.Ordinal))
                {
                    return new StagedRasterHydration(
                        job,
                        workspace,
                        $"Staged raster input '{staged.ArtifactReference}' targets a different output store.");
                }

                if (staged.Content.SizeBytes > options.MaxStagedArtifactBytes)
                {
                    return new StagedRasterHydration(
                        job,
                        workspace,
                        $"Staged raster input '{staged.ArtifactReference}' size exceeds configured MaxStagedArtifactBytes={options.MaxStagedArtifactBytes}.");
                }

                if (!await ArtifactStoreMeter.MeasureLeaseAsync(
                        () => _outputStore.TryAcquireReadLeaseAsync(objectKey, staging.ReadLeaseDuration, cancellationToken),
                        cancellationToken).ConfigureAwait(false))
                {
                    return new StagedRasterHydration(
                        job,
                        workspace,
                        $"Staged raster input '{staged.ArtifactReference}' is unavailable for a protected read.");
                }

                await using var source = await ArtifactStoreMeter.MeasureOpenAsync(
                    () => _outputStore.OpenReadAsync(objectKey, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (source is null)
                {
                    return new StagedRasterHydration(
                        job,
                        workspace,
                        $"Staged raster input '{staged.ArtifactReference}' is unavailable in the configured output store.");
                }

                var fileName = $"source-{index}.tif";
                var outputPath = Path.Join(workspace, fileName);
                var copied = 0L;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var output = new FileStream(
                    outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        copied = checked(copied + read);
                        if (copied > staged.Content.SizeBytes || copied > options.MaxStagedArtifactBytes)
                        {
                            return new StagedRasterHydration(
                                job,
                                workspace,
                                $"Staged raster input '{staged.ArtifactReference}' exceeded its declared size while materializing.");
                        }

                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }

                if (copied != staged.Content.SizeBytes)
                {
                    return new StagedRasterHydration(
                        job,
                        workspace,
                        $"Staged raster input '{staged.ArtifactReference}' did not match its declared size.");
                }

                var expected = staged.Content.Checksum;
                if (expected is null
                    || !string.Equals(expected.Algorithm, "sha256", StringComparison.Ordinal)
                    || !string.Equals(
                        expected.Value,
                        Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return new StagedRasterHydration(
                        job,
                        workspace,
                        $"Staged raster input '{staged.ArtifactReference}' failed content-integrity verification.");
                }

                var inputName = parameterKey[GdalWorkerParameterKeys.StepRasterSourcePrefix.Length..];
                parameters[GdalWorkerParameterKeys.HydratedStagedSourcePrefix + inputName] = outputPath;
            }

            return new StagedRasterHydration(
                job with { Spec = job.Spec with { Parameters = parameters } },
                workspace,
                null);
        }
        catch
        {
            GdalScratch.TryCleanup(workspace, _logger);
            throw;
        }
    }

    private sealed record StagedRasterHydration(
        ExecutionJobRecord Job,
        string? Workspace,
        string? Failure);

    private static partial class Log
    {
        [LoggerMessage(9230, LogLevel.Warning,
            "GDAL dispatch executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9231, LogLevel.Warning,
            "GDAL dispatch executor failed to emit raster execution telemetry for job {OperationId}")]
        public static partial void TelemetryEmitFailed(ILogger logger, string operationId, Exception exception);
    }
}
