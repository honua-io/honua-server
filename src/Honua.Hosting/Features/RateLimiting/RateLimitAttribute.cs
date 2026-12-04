// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.RateLimiting;

// A fixed per-caller ceiling, or a named throttle whose ceiling comes from RateLimiting:Throttles.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RateLimitAttribute : Attribute
{
    public RateLimitAttribute(int requestsPerMinute)
    {
        RequestsPerMinute = requestsPerMinute;
    }

    public RateLimitAttribute(EndpointThrottle throttle)
    {
        Throttle = throttle;
    }

    public int RequestsPerMinute { get; }

    public EndpointThrottle? Throttle { get; }
}
