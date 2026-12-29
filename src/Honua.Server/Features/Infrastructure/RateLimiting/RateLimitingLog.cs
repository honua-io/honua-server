// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.RateLimiting;

internal static partial class RateLimitingLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to check rate limit for {KeyFamily} {KeyHash}, allowing request")]
    public static partial void RateLimitCheckFailed(ILogger logger, string keyFamily, string keyHash, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to check shared rate-limit store for {KeyFamily} {KeyHash}; refusing request with HTTP 503")]
    public static partial void RateLimitStoreUnavailableRefused(ILogger logger, string keyFamily, string keyHash, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate limit exceeded for {KeyFamily} {KeyHash}. Requests: {RequestCount}/{Limit}")]
    public static partial void RateLimitExceeded(ILogger logger, string keyFamily, string keyHash, int requestCount, int limit);

    [LoggerMessage(
        EventId = 2761,
        Level = LogLevel.Warning,
        Message = "Process-local rate-limit table is at capacity ({Capacity}); evicting the least-recently-used counter")]
    public static partial void MemoryCounterCapacityEvicted(ILogger logger, int capacity);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate limit policies could not be read; enforcing the global limit")]
    public static partial void PolicyStoreUnavailable(ILogger logger, Exception exception);
}
