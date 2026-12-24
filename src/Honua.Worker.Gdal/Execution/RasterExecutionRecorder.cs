// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

internal sealed record RasterExecutionOutcome(
    RasterTelemetryAdmissionClass Admission,
    RasterTelemetryOutcome Outcome,
    string ReasonCode)
{
    public RasterTelemetryFailureClass? FailureClass { get; init; }

    public static RasterExecutionOutcome Refused(RasterTelemetryAdmissionClass admission, string reasonCode)
        => new(admission, RasterTelemetryOutcome.Refused, reasonCode);

    public static RasterExecutionOutcome Failed(RasterTelemetryFailureClass failureClass, string reasonCode)
        => new(
            RasterTelemetryAdmissionClass.Accepted,
            failureClass == RasterTelemetryFailureClass.TimeLimit
                ? RasterTelemetryOutcome.TimedOut
                : RasterTelemetryOutcome.Failed,
            reasonCode)
        { FailureClass = failureClass };
}

// Collects what one dispatch does. It flows with the async call chain, so the probes, runners and
// stores that see a measurement report it here without passing it through every executor.
internal sealed class RasterExecutionRecorder
{
    private static readonly AsyncLocal<RasterExecutionRecorder?> ActiveRecorder = new();

    private readonly Lock _gate = new();
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly ExecutionJobRecord _job;
    private readonly DeclaredRasterSources _declaredSources;
    private readonly Dictionary<string, GdalRasterDimensionGuard.RasterDimensions> _openedInputs = new(StringComparer.Ordinal);

    private ArtifactIoTally _reads;
    private ArtifactIoTally _writes;
    private long? _cacheBypasses;
    private long? _plannedOutputCells;
    private long? _zoneCount;
    private long? _outputCells;
    private long? _outputBytes;
    private long? _peakRssBytes;
    private long? _peakScratchBytes;
    private double? _registrationSeconds;

    private RasterExecutionRecorder(ExecutionJobRecord job)
    {
        _job = job;
        _declaredSources = DeclaredRasterSources.Read(job.Spec.Parameters);
    }

    public static RasterExecutionRecorder? Current => ActiveRecorder.Value;

    public RasterExecutionOutcome? ToolFailure { get; private set; }

    public bool ArtifactStoreFailed => _reads.Failures > 0 || _writes.Failures > 0;

    // The job was cancelled or taken over, so its output was not registered.
    public bool OutputRejected { get; private set; }

    // Current is cleared when the calling async method returns.
    public static RasterExecutionRecorder Begin(ExecutionJobRecord job)
        => ActiveRecorder.Value = new RasterExecutionRecorder(job);

    public void ObserveOpenedInput(string inputPath, GdalRasterDimensionGuard.RasterDimensions dimensions)
        => Update(() => _openedInputs[inputPath] = dimensions);

    public void ObservePlannedOutput(double cells) => Update(() => _plannedOutputCells = (long)cells);

    public void ObserveZones(int count) => Update(() => _zoneCount = count);

    public void ObserveRejectedOutput() => Update(() => OutputRejected = true);

    public void ObserveOutputBytes(long bytes) => Update(() => _outputBytes = (_outputBytes ?? 0) + bytes);

    public void ObserveOutputGrid(long width, long height)
        => Update(() => _outputCells = RasterMagnitude.Sum([_outputCells ?? 0, RasterMagnitude.Product(width, height)]));

    public void ObserveRegistration(TimeSpan elapsed)
        => Update(() => _registrationSeconds = (_registrationSeconds ?? 0) + elapsed.TotalSeconds);

    public void ObserveCacheBypass() => Update(() => _cacheBypasses = (_cacheBypasses ?? 0) + 1);

    public void ObserveArtifactRead(ArtifactIoTally operation) => Update(() => _reads += operation);

    public void ObserveArtifactWrite(ArtifactIoTally operation) => Update(() => _writes += operation);

    public void ObservePeakRss(long bytes) => Update(() => _peakRssBytes = Math.Max(_peakRssBytes ?? 0, bytes));

    public void ObserveScratch(long bytes) => Update(() => _peakScratchBytes = Math.Max(_peakScratchBytes ?? 0, bytes));

    public void ObserveToolTimeLimit()
        => Update(() => ToolFailure = RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.TimeLimit, "tool-time-limit"));

    // For an executor that carries on without what the failed tool would have given it.
    public void ForgetToolFailure() => Update(() => ToolFailure = null);

    public void ObserveToolResult(GdalCommandResult result)
    {
        if (!result.Succeeded)
        {
            Update(() => ToolFailure = RasterFailureClassifier.ClassifyTool(result));
        }
    }

    public RasterExecutionTelemetrySummary Complete(RasterExecutionOutcome outcome)
    {
        lock (_gate)
        {
            var placement = GdalRasterExecutionTelemetry.ResolvePlacement();
            return new RasterExecutionTelemetrySummary
            {
                Placement = placement,
                BackendFamily = placement == RasterExecutionPlacement.Batch
                    ? RasterTelemetryBackendFamily.AwsBatch
                    : RasterTelemetryBackendFamily.LocalNative,
                WorkerVersion = GdalRasterExecutionTelemetry.ResolveWorkerVersion(),
                InputResidencies = _declaredSources.Residencies,
                Admission = outcome.Admission,
                Outcome = outcome.Outcome,
                ReasonCode = outcome.ReasonCode,
                FailureClass = outcome.FailureClass,
                Estimate = _declaredSources.Estimate(_openedInputs.Values) with
                {
                    OutputCells = _zoneCount is null ? _plannedOutputCells : null,
                    ZoneCount = _zoneCount,
                },
                Actual = BuildActual(),
            };
        }
    }

    private RasterExecutionActualSummary BuildActual()
    {
        var opened = RasterInputTotals.Of(_openedInputs.Values);
        var requests = _reads.Requests + _writes.Requests;
        return new RasterExecutionActualSummary
        {
            InputCells = opened?.Cells,
            DecodedBytes = opened?.DecodedBytes,
            OutputCells = _outputCells,
            OutputBytes = _outputBytes,
            ArtifactReadBytes = _reads.WhenUsed(_reads.Bytes),
            ArtifactWriteBytes = _writes.WhenUsed(_writes.Bytes),
            ArtifactRequestCount = requests > 0 ? requests : null,
            ArtifactReadRequestCount = _reads.WhenUsed(_reads.Requests),
            ArtifactWriteRequestCount = _writes.WhenUsed(_writes.Requests),
            ArtifactReadFailureCount = _reads.WhenUsed(_reads.Failures),
            ArtifactWriteFailureCount = _writes.WhenUsed(_writes.Failures),
            ArtifactReadSeconds = _reads.WhenUsed(_reads.Seconds),
            ArtifactWriteSeconds = _writes.WhenUsed(_writes.Seconds),
            CacheBypassCount = _cacheBypasses,
            PeakRssBytes = _peakRssBytes,
            PeakScratchBytes = _peakScratchBytes,
            QueueSeconds = _job is { AttemptCount: <= 1, ManualRetryGeneration: 0 } ? SecondsBetween(_job.CreatedAt, _job.ClaimedAt) : null,
            StartSeconds = SecondsBetween(_job.ClaimedAt, _startedAt),
            RunSeconds = Stopwatch.GetElapsedTime(_startTimestamp).TotalSeconds,
            PublicationSeconds = _writes.WhenUsed(_writes.Seconds),
            RegistrationSeconds = _registrationSeconds,
        };
    }

    // The two instants can come from different clocks, so a small negative difference reads as zero.
    private static double? SecondsBetween(DateTimeOffset? from, DateTimeOffset? to)
        => to - from is { } elapsed ? Math.Max(0, elapsed.TotalSeconds) : null;

    private void Update(Action change)
    {
        lock (_gate)
        {
            change();
        }
    }
}

internal readonly record struct ArtifactIoTally
{
    public long Bytes { get; init; }

    public long Requests { get; init; }

    public long Failures { get; init; }

    public double Seconds { get; init; }

    public static ArtifactIoTally operator +(ArtifactIoTally left, ArtifactIoTally right) => new()
    {
        Bytes = left.Bytes + right.Bytes,
        Requests = left.Requests + right.Requests,
        Failures = left.Failures + right.Failures,
        Seconds = left.Seconds + right.Seconds,
    };

    public T? WhenUsed<T>(T value)
        where T : struct
        => Requests > 0 ? value : null;
}
