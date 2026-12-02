// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Rendering;

internal static partial class HeavyWorkAdmissionLog
{
    [LoggerMessage(
        EventId = 3474,
        Level = LogLevel.Warning,
        Message = "Shedding heavy operation '{Operation}' due to memory pressure ({Details})")]
    public static partial void RequestShedMemoryPressure(
        ILogger logger,
        string operation,
        string details);

    [LoggerMessage(
        EventId = 3475,
        Level = LogLevel.Warning,
        Message = "Shedding heavy operation '{Operation}' due to concurrency limit ({Details})")]
    public static partial void RequestShedConcurrency(
        ILogger logger,
        string operation,
        string details);

    [LoggerMessage(
        EventId = 3476,
        Level = LogLevel.Information,
        Message = "Heavy-work admission gate recovered after shedding (operation='{Operation}', {Details})")]
    public static partial void AdmissionRecovered(
        ILogger logger,
        string operation,
        string details);
}
