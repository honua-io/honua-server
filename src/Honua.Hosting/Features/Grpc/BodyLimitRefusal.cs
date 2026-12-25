// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;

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

    internal static async Task HandleAsync(HttpContext context, RequestDelegate handle)
    {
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
