// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Thread-safe scripted <see cref="HttpMessageHandler"/> for unit and component tests.
/// Supports queued responses, delegate-based responders, and captured request inspection.
/// </summary>
public sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responders = new();
    private readonly ConcurrentQueue<HttpRequestMessage> _requests = new();
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _fallbackResponder;

    public StubHttpMessageHandler()
    {
    }

    private StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fallbackResponder)
    {
        _fallbackResponder = fallbackResponder;
    }

    public IReadOnlyList<HttpRequestMessage> Requests => _requests.ToArray();

    public bool ThrowOnEmptyQueue { get; init; } = true;

    public static StubHttpMessageHandler FromDelegate(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        ArgumentNullException.ThrowIfNull(responder);
        return new StubHttpMessageHandler((request, _) => Task.FromResult(responder(request)));
    }

    public static StubHttpMessageHandler FromDelegate(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        ArgumentNullException.ThrowIfNull(responder);
        return new StubHttpMessageHandler(responder);
    }

    public StubHttpMessageHandler Enqueue(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        _responders.Enqueue((_, _) => Task.FromResult(response));
        return this;
    }

    public StubHttpMessageHandler Enqueue(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        ArgumentNullException.ThrowIfNull(responder);
        _responders.Enqueue((request, _) => Task.FromResult(responder(request)));
        return this;
    }

    public StubHttpMessageHandler Enqueue(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        ArgumentNullException.ThrowIfNull(responder);
        _responders.Enqueue(responder);
        return this;
    }

    public StubHttpMessageHandler EnqueueJson(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
        => EnqueueText(json, "application/json", statusCode);

    public StubHttpMessageHandler EnqueueText(string body, string mediaType = "text/plain", HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);

        _responders.Enqueue((_, _) =>
        {
            var content = new StringContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return Task.FromResult(new HttpResponseMessage(statusCode) { Content = content });
        });

        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);

        if (_responders.TryDequeue(out var responder))
        {
            return responder(request, cancellationToken);
        }

        if (_fallbackResponder is not null)
        {
            return _fallbackResponder(request, cancellationToken);
        }

        if (!ThrowOnEmptyQueue)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        throw new InvalidOperationException(
            $"StubHttpMessageHandler received an unexpected request ({request.Method} {request.RequestUri}) with no queued response.");
    }
}
