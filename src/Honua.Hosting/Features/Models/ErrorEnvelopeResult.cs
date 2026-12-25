// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Models;

// A handler can create an error and then answer with something else, so the code is recorded when the error is written.
internal sealed class ErrorEnvelopeResult(IResult envelope, int errorCode)
    : IResult, IStatusCodeHttpResult, IValueHttpResult, IContentTypeHttpResult
{
    public int? StatusCode => (envelope as IStatusCodeHttpResult)?.StatusCode;

    public object? Value => (envelope as IValueHttpResult)?.Value;

    public string? ContentType => (envelope as IContentTypeHttpResult)?.ContentType;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ServedOutcome.RecordErrorCode(httpContext, errorCode);
        return envelope.ExecuteAsync(httpContext);
    }
}
