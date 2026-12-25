// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.AspNetCore.Server;
using Honua.Core.Configuration;
using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Grpc;

// What one message may hold after decompression. A caller without an identity gets the read-only body ceiling.
internal readonly record struct GrpcMessageLimits(EditLimits Edits, long MaxMessageBytes)
{
    // Room for one entry per 16 bytes: a coordinate pair takes 20, so a message of real coordinates always fits.
    internal const int BytesPerEntry = 16;

    // The message parser has no access to the request, so the caller is found through the current request context.
    private static readonly HttpContextAccessor _currentRequest = new();

    public long MaxEntries => Math.Max(1, MaxMessageBytes / BytesPerEntry);

    public static GrpcMessageLimits ForCurrentRequest()
        => For(_currentRequest.HttpContext
            ?? throw new InvalidOperationException("A gRPC message can only be read within a request."));

    internal static GrpcMessageLimits For(HttpContext context)
    {
        var limits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value;
        var configured = context.RequestServices.GetRequiredService<IOptions<GrpcServiceOptions>>()
            .Value.MaxReceiveMessageSize ?? int.MaxValue;
        var ceiling = context.User.Identity?.IsAuthenticated == true
            ? configured
            : Math.Min(configured, LimitsEnforcementMiddleware.ResolveReadOnlyCeiling(limits));
        return new GrpcMessageLimits(limits.Edits, Math.Min(ceiling, EndpointLimit(context) ?? ceiling));
    }

    internal static long? EndpointLimit(HttpContext context)
        => context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;
}
