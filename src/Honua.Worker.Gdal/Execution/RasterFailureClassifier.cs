// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

// Turns a result, an exception or a tool exit into a bounded reason code. Error text decides the
// code but never leaves this class: it can name objects, paths and hosts.
internal static class RasterFailureClassifier
{
    private const int KilledExitCode = 137;
    private const int NoSpaceLeftErrno = 28;

    private static readonly string[] ScratchFullMessages = ["No space left on device", "Disk quota exceeded"];
    private static readonly string[] OutOfMemoryMessages = ["out of memory", "Cannot allocate memory", "bad_alloc", "MemoryError"];

    public static RasterExecutionOutcome ClassifyTool(GdalCommandResult result)
    {
        if (Mentions(result.StandardError, ScratchFullMessages))
        {
            return RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.ScratchCapacity, "scratch-exhausted");
        }

        if (Mentions(result.StandardError, OutOfMemoryMessages))
        {
            return RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.MemoryCapacity, "memory-exhausted");
        }

        // The worker's own kills surface as a cancellation, so this one came from the kernel or container.
        return result.ExitCode == KilledExitCode
            ? RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.MemoryCapacity, "tool-killed")
            : RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.Algorithm, "tool-failed");
    }

    public static RasterExecutionOutcome ClassifyResult(JobExecutionResult result, RasterExecutionRecorder recorder)
    {
        if (result.Status == ExecutionJobStatus.Succeeded)
        {
            return new(RasterTelemetryAdmissionClass.Accepted, RasterTelemetryOutcome.Succeeded, "ok");
        }

        if (result.Status == ExecutionJobStatus.Cancelled)
        {
            return Cancelled();
        }

        if (recorder.ToolFailure is { FailureClass: not RasterTelemetryFailureClass.Algorithm } resourceFailure)
        {
            return resourceFailure;
        }

        if (recorder.ArtifactStoreFailed)
        {
            return ArtifactStoreFailure();
        }

        return result.IsRetryable
            ? recorder.ToolFailure ?? RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.Other, "execution-failed")
            : RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.Input, "input-invalid");
    }

    public static RasterExecutionOutcome ClassifyException(Exception exception, RasterExecutionRecorder recorder)
        => exception switch
        {
            _ when recorder.ArtifactStoreFailed => ArtifactStoreFailure(),
            OperationCanceledException when recorder.ToolFailure is { } toolFailure => toolFailure,
            IOException { HResult: NoSpaceLeftErrno } =>
                RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.ScratchCapacity, "scratch-exhausted"),
            OutOfMemoryException =>
                RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.MemoryCapacity, "memory-exhausted"),
            _ => RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.Other, "unhandled-exception"),
        };

    public static RasterExecutionOutcome Cancelled()
        => new(RasterTelemetryAdmissionClass.Accepted, RasterTelemetryOutcome.Cancelled, "cancelled");

    private static RasterExecutionOutcome ArtifactStoreFailure()
        => RasterExecutionOutcome.Failed(RasterTelemetryFailureClass.ArtifactStorage, "artifact-store-failed");

    private static bool Mentions(string text, string[] messages)
        => messages.Any(message => text.Contains(message, StringComparison.OrdinalIgnoreCase));
}
