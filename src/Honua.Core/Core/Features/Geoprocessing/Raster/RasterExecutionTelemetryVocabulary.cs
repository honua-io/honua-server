// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Geoprocessing.Raster;

public enum RasterExecutionPlacement
{
    [JsonStringEnumMemberName("local")]
    Local,

    [JsonStringEnumMemberName("batch")]
    Batch,
}

public enum RasterInputResidency
{
    [JsonStringEnumMemberName("object-store")]
    ObjectStore,

    [JsonStringEnumMemberName("staged-artifact")]
    StagedArtifact,

    [JsonStringEnumMemberName("inline")]
    Inline,

    [JsonStringEnumMemberName("external")]
    External,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

public enum RasterTelemetryAdmissionClass
{
    [JsonStringEnumMemberName("accepted")]
    Accepted,

    [JsonStringEnumMemberName("capability")]
    Capability,

    [JsonStringEnumMemberName("policy")]
    Policy,

    [JsonStringEnumMemberName("health")]
    Health,

    [JsonStringEnumMemberName("capacity")]
    Capacity,

    [JsonStringEnumMemberName("resource")]
    Resource,

    [JsonStringEnumMemberName("security")]
    Security,

    [JsonStringEnumMemberName("semantic")]
    Semantic,

    [JsonStringEnumMemberName("input")]
    Input,

    [JsonStringEnumMemberName("backend")]
    Backend,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

public enum RasterTelemetryOutcome
{
    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    [JsonStringEnumMemberName("timed-out")]
    TimedOut,

    [JsonStringEnumMemberName("promoted")]
    Promoted,

    [JsonStringEnumMemberName("refused")]
    Refused,

    [JsonStringEnumMemberName("in-progress")]
    InProgress,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

// What ended a failed execution. Capacity is split by resource because each needs a different fix.
public enum RasterTelemetryFailureClass
{
    [JsonStringEnumMemberName("scratch-capacity")]
    ScratchCapacity,

    [JsonStringEnumMemberName("memory-capacity")]
    MemoryCapacity,

    [JsonStringEnumMemberName("time-limit")]
    TimeLimit,

    [JsonStringEnumMemberName("artifact-storage")]
    ArtifactStorage,

    [JsonStringEnumMemberName("algorithm")]
    Algorithm,

    [JsonStringEnumMemberName("input")]
    Input,

    [JsonStringEnumMemberName("other")]
    Other,
}

public enum RasterTelemetryPhase
{
    [JsonStringEnumMemberName("queue")]
    Queue,

    [JsonStringEnumMemberName("start")]
    Start,

    [JsonStringEnumMemberName("run")]
    Run,

    [JsonStringEnumMemberName("publish")]
    Publish,

    [JsonStringEnumMemberName("register")]
    Register,

    [JsonStringEnumMemberName("cleanup")]
    Cleanup,

    [JsonStringEnumMemberName("cancel")]
    Cancel,
}

public enum RasterTelemetryBackendFamily
{
    [JsonStringEnumMemberName("local-native")]
    LocalNative,

    [JsonStringEnumMemberName("aws-batch")]
    AwsBatch,

    [JsonStringEnumMemberName("other-remote")]
    OtherRemote,
}

public enum RasterTelemetryIoOperation
{
    [JsonStringEnumMemberName("read")]
    Read,

    [JsonStringEnumMemberName("range-read")]
    RangeRead,

    [JsonStringEnumMemberName("write")]
    Write,
}

public enum RasterTelemetryCacheResult
{
    [JsonStringEnumMemberName("hit")]
    Hit,

    [JsonStringEnumMemberName("miss")]
    Miss,

    [JsonStringEnumMemberName("bypass")]
    Bypass,

    [JsonStringEnumMemberName("error")]
    Error,
}

public enum RasterBatchPricingModel
{
    [JsonStringEnumMemberName("on-demand")]
    OnDemand,

    [JsonStringEnumMemberName("spot")]
    Spot,

    [JsonStringEnumMemberName("blended")]
    Blended,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

public enum RasterBatchJobStatus
{
    [JsonStringEnumMemberName("submitted")]
    Submitted,

    [JsonStringEnumMemberName("pending")]
    Pending,

    [JsonStringEnumMemberName("runnable")]
    Runnable,

    [JsonStringEnumMemberName("starting")]
    Starting,

    [JsonStringEnumMemberName("running")]
    Running,

    [JsonStringEnumMemberName("succeeded")]
    Succeeded,

    [JsonStringEnumMemberName("failed")]
    Failed,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

public sealed record RasterBatchMetricDimensions
{
    public required RasterExecutionPlacement Placement { get; init; }

    public required RasterTelemetryBackendFamily BackendFamily { get; init; }

    public required RasterBatchPricingModel PricingModel { get; init; }

    public required RasterBatchJobStatus BatchStatus { get; init; }

    public required RasterTelemetryOutcome Outcome { get; init; }
}
