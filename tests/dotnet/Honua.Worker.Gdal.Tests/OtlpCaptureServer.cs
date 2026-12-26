// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Honua.Worker.Gdal.Tests;

// OTLP protobuf stores names, attribute keys and string values as plain UTF-8, so a captured body
// can be searched for them without a protobuf reader.
internal sealed class OtlpCaptureServer : IAsyncDisposable
{
    private readonly ConcurrentQueue<(string Path, string Body)> _requests = new();
    private readonly WebApplication _app;

    private OtlpCaptureServer(WebApplication app) => _app = app;

    public string Endpoint => _app.Urls.Single();

    public string Metrics => BodiesFor("/v1/metrics");

    public string Traces => BodiesFor("/v1/traces");

    public IReadOnlyCollection<string> Paths => [.. _requests.Select(request => request.Path).Distinct()];

    public static async Task<OtlpCaptureServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var server = new OtlpCaptureServer(app);
        app.Run(server.CaptureAsync);
        await app.StartAsync();
        return server;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task CaptureAsync(HttpContext context)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body);
        _requests.Enqueue((context.Request.Path, Encoding.UTF8.GetString(body.ToArray())));
        context.Response.ContentType = "application/x-protobuf";
    }

    private string BodiesFor(string path)
        => string.Concat(_requests.Where(request => request.Path == path).Select(request => request.Body));
}
