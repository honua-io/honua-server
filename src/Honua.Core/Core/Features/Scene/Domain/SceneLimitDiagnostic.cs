// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Scene.Domain;

public sealed record SceneLimitDiagnostic(SceneLimit Limit, long Maximum, long? Requested)
{
    private const int CapacityRetrySeconds = 5;

    public string Name => Limit.ToWireValue();

    public string Code => Limit switch
    {
        SceneLimit.SourceBytes => SceneGenerationErrorCodes.SourceTooLarge,
        SceneLimit.AdmittedBytes or SceneLimit.DeploymentInFlightBytes when Requested > Maximum
            => SceneGenerationErrorCodes.SourceTooLarge,
        SceneLimit.OutputBytes or SceneLimit.OutputObjects => SceneGenerationErrorCodes.OutputLimitExceeded,
        SceneLimit.PointCount => SceneGenerationErrorCodes.PointLimitExceeded,
        SceneLimit.PreparationDuration or SceneLimit.JobDuration => SceneGenerationErrorCodes.DurationLimitExceeded,
        SceneLimit.StoredBytes => SceneGenerationErrorCodes.StorageExhausted,
        _ => SceneGenerationErrorCodes.CapacityExhausted,
    };

    public string Scope => Limit switch
    {
        SceneLimit.SourceBytes or SceneLimit.PreparationDuration => "request",
        SceneLimit.OutputBytes or SceneLimit.OutputObjects or SceneLimit.PointCount or SceneLimit.JobDuration => "job",
        SceneLimit.AdmittedJobs or SceneLimit.AdmittedBytes => "instance",
        _ => "deployment",
    };

    // Only capacity held by running jobs frees itself; every other limit needs a smaller source or a larger budget.
    public int? RetryAfterSeconds
        => Code == SceneGenerationErrorCodes.CapacityExhausted ? CapacityRetrySeconds : null;

    public string Message
    {
        get
        {
            var reached = Requested is { } requested
                ? string.Create(CultureInfo.InvariantCulture, $"{requested} was requested and the {Scope} limit '{Name}' is {Maximum}.")
                : string.Create(CultureInfo.InvariantCulture, $"The {Scope} limit '{Name}' of {Maximum} was reached.");
            return $"{Code}: {reached}";
        }
    }
}
