// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts;

internal static class AlertDispatchRetryPolicy
{
    public static DateTimeOffset ComputeNextAttempt(
        int attemptNumber,
        DateTimeOffset now,
        AlertDispatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var exponent = Math.Clamp(attemptNumber - 1, 0, 10);
        var multiplier = 1L << exponent;

        var initialTicks = Math.Max(0L, options.InitialBackoff.Ticks);
        var maxTicks = Math.Max(0L, options.MaxBackoff.Ticks);
        var delayTicks = initialTicks > maxTicks / multiplier
            ? maxTicks
            : initialTicks * multiplier;
        var delay = TimeSpan.FromTicks(delayTicks);

        return DateTimeOffset.MaxValue - now < delay
            ? DateTimeOffset.MaxValue
            : now + delay;
    }
}
