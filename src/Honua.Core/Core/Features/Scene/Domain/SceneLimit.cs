// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Scene.Domain;

public enum SceneLimit
{
    SourceBytes,
    OutputBytes,
    OutputObjects,
    PointCount,
    PreparationDuration,
    JobDuration,
    AdmittedJobs,
    AdmittedBytes,
    DeploymentJobs,
    DeploymentInFlightBytes,
    StoredBytes,
}

public static class SceneLimitExtensions
{
    public static string ToWireValue(this SceneLimit limit) => limit switch
    {
        SceneLimit.SourceBytes => "source_bytes",
        SceneLimit.OutputBytes => "output_bytes",
        SceneLimit.OutputObjects => "output_objects",
        SceneLimit.PointCount => "point_count",
        SceneLimit.PreparationDuration => "preparation_duration_seconds",
        SceneLimit.JobDuration => "job_duration_seconds",
        SceneLimit.AdmittedJobs => "admitted_jobs",
        SceneLimit.AdmittedBytes => "admitted_bytes",
        SceneLimit.DeploymentJobs => "deployment_jobs",
        SceneLimit.DeploymentInFlightBytes => "deployment_in_flight_bytes",
        SceneLimit.StoredBytes => "stored_bytes",
        _ => throw new ArgumentOutOfRangeException(nameof(limit), limit, "Unknown scene limit."),
    };
}
