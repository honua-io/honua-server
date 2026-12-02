// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Rendering;

internal static partial class HeavyWorkAdmissionLog
{
    [LoggerMessage(
        EventId = 3474,
        Level = LogLevel.Warning,
        Message = "Shedding heavy operation '{Operation}' due to memory pressure ({MemoryLoadPercent:F1}% >= {ThresholdPercent:F1}%, active={ActiveConcurrency}, retryAfter={RetryAfterSeconds}s)")]
    public static partial void RequestShedMemoryPressure(
        ILogger logger,
        string operation,
        double memoryLoadPercent,
        double thresholdPercent,
        int activeConcurrency,
        int retryAfterSeconds);

    [LoggerMessage(
        EventId = 3475,
        Level = LogLevel.Warning,
        Message = "Shedding heavy operation '{Operation}' due to concurrency limit (active={ActiveConcurrency}/{MaxConcurrency}, retryAfter={RetryAfterSeconds}s)")]
    public static partial void RequestShedConcurrency(
        ILogger logger,
        string operation,
        int activeConcurrency,
        int maxConcurrency,
        int retryAfterSeconds);

    [LoggerMessage(
        EventId = 3476,
        Level = LogLevel.Information,
        Message = "Heavy-work admission gate recovered after shedding (operation='{Operation}', memoryLoadPercent={MemoryLoadPercent:F1}%, active={ActiveConcurrency})")]
    public static partial void AdmissionRecovered(
        ILogger logger,
        string operation,
        double memoryLoadPercent,
        int activeConcurrency);
}
