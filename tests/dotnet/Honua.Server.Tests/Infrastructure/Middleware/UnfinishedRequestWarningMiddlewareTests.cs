// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Honua.Server.Tests.Infrastructure.Middleware;

public sealed class UnfinishedRequestWarningMiddlewareTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly RecordingLogger<UnfinishedRequestWarningMiddleware> _logger = new();

    [UnitTest]
    public async Task RequestThatDoesNotEnd_IsNamedOnceWhileItStillRuns()
    {
        var unfinished = new TaskCompletionSource();
        var request = InvokeAsync(unfinished.Task);

        _time.Advance(UnfinishedRequestWarningMiddleware.Threshold - TimeSpan.FromSeconds(1));
        Assert.Empty(_logger.Entries);
        _time.Advance(TimeSpan.FromHours(1));

        var warning = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("GET /rest/services/parcels", warning.Message, StringComparison.Ordinal);
        Assert.Contains("request-1", warning.Message, StringComparison.Ordinal);
        Assert.Contains("60 s", warning.Message, StringComparison.Ordinal);
        Assert.False(request.IsCompleted);
        unfinished.SetResult();
        await request;
    }

    [UnitTest]
    public async Task RequestThatEnded_IsNotNamedLater()
    {
        await InvokeAsync(Task.CompletedTask);

        _time.Advance(TimeSpan.FromHours(1));

        Assert.Empty(_logger.Entries);
    }

    [UnitTest]
    public async Task OpenEventStream_IsNotNamed()
    {
        var unfinished = new TaskCompletionSource();
        var request = InvokeAsync(unfinished.Task, "text/event-stream");

        _time.Advance(TimeSpan.FromHours(1));

        Assert.Empty(_logger.Entries);
        unfinished.SetResult();
        await request;
    }

    private Task InvokeAsync(Task work, string? contentType = null)
    {
        var context = new DefaultHttpContext { TraceIdentifier = "request-1" };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/rest/services/parcels";
        context.Response.ContentType = contentType;
        return new UnfinishedRequestWarningMiddleware(_ => work, _time, _logger).InvokeAsync(context);
    }
}
