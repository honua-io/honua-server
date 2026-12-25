// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Infrastructure.Grpc;

// A body of undeclared length passes the request body limit only while it is read. The framework would report that
// as an unknown handler error, so the caller gets the message size status instead.
internal static class BodyLimitRefusal
{
    public static GrpcServiceEndpointConventionBuilder WithBodyLimitRefusal(this GrpcServiceEndpointConventionBuilder service)
    {
        service.Add(static endpoint =>
        {
            if (endpoint.RequestDelegate is { } handle)
            {
                endpoint.RequestDelegate = context => HandleAsync(context, handle);
            }
        });
        return service;
    }

    // For a service from a library, whose requests cannot be counted.
    public static GrpcServiceEndpointConventionBuilder WithMessageSizeLimit(
        this GrpcServiceEndpointConventionBuilder service, int maxBytes)
        => service.WithBodyLimitRefusal().WithMetadata(new RequestSizeLimitAttribute(maxBytes));

    internal static async Task HandleAsync(HttpContext context, RequestDelegate handle)
    {
        ApplyEndpointLimit(context);
        var body = new LimitedBody(PipeReader.Create(new LimitedStream(context)));
        context.Features.Set<IRequestBodyPipeFeature>(body);
        try
        {
            await handle(context).ConfigureAwait(false);
        }
        finally
        {
            await body.Reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    private static void ApplyEndpointLimit(HttpContext context)
    {
        if (GrpcMessageLimits.EndpointLimit(context) is { } limit
            && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
        {
            body.MaxRequestBodySize = Math.Min(limit, body.MaxRequestBodySize ?? limit);
        }
    }

    private sealed record LimitedBody(PipeReader Reader) : IRequestBodyPipeFeature;

    // The server completes its own reader, so that one stays open.
    private sealed class LimitedStream(HttpContext context) : ForwardOnlyStream(context.Request.BodyReader.AsStream(leaveOpen: true))
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await Source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (BadHttpRequestException refusal) when (refusal.StatusCode == StatusCodes.Status413PayloadTooLarge
                && context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize is { } limit)
            {
                throw CountedRequestBinder.MessageTooLarge(limit);
            }
        }
    }
}
