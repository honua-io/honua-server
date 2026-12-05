// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Honua.Infrastructure.Monitoring;

namespace Honua.Infrastructure.Middleware;

// Serving latency measures how long a caller waits for an answer. A request finished while the process is still
// warming up says nothing about steady-state serving, and a long-lived connection's elapsed time is how long the
// client stayed connected, so neither is a latency sample.
internal static class ServingLatencySampling
{
    private const string EventStreamContentType = "text/event-stream";

    private static readonly DateTimeOffset ProcessStartedAt = ReadProcessStartedAt();

    internal static bool Counts(HttpContext context, OpsFindingsOptions options)
        => !IsWarmingUp(DateTimeOffset.UtcNow, ProcessStartedAt, options) && !IsLongLivedConnection(context);

    internal static bool IsWarmingUp(DateTimeOffset now, DateTimeOffset processStartedAt, OpsFindingsOptions options)
        => now < processStartedAt + TimeSpan.FromMinutes(options.ServingLatencyWarmUpMinutes);

    internal static bool IsLongLivedConnection(HttpContext context)
        => context.WebSockets.IsWebSocketRequest
            || context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols
            || (context.Response.ContentType?.StartsWith(EventStreamContentType, StringComparison.OrdinalIgnoreCase) ?? false)
            || context.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>()?.Method.Type is MethodType.ServerStreaming
                or MethodType.ClientStreaming or MethodType.DuplexStreaming;

    private static DateTimeOffset ReadProcessStartedAt()
    {
        using var process = Process.GetCurrentProcess();
        return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
    }
}
