// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Honua.Infrastructure.Compression;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[Protocol(TestProtocols.Infrastructure)]
public sealed class ContentCodingEntityTagsTests : IAsyncLifetime
{
    private const string StrongTag = "\"v1\"";
    private const string WeakTag = "W/\"w1\"";
    private static readonly string Payload = new('x', 4096);

    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
        _app = builder.Build();
        _app.Use(ContentCodingEntityTags.ApplyAsync);
        _app.UseResponseCompression();
        _app.MapGet("/strong", (HttpContext context) => Conditional(context, StrongTag));
        _app.MapGet("/weak", (HttpContext context) => Conditional(context, WeakTag));
        _app.MapPut("/strong", (HttpContext context) =>
            context.Request.Headers.IfMatch.ToString() == StrongTag
                ? Results.NoContent()
                : Results.StatusCode(StatusCodes.Status412PreconditionFailed));
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [UnitTest]
    public async Task Get_GzipAndIdentity_SuffixOnlyTheCompressedStrongValidator()
    {
        using var identity = await GetAsync("/strong", "identity");
        using var gzip = await GetAsync("/strong", "gzip");

        identity.Headers.ETag!.ToString().Should().Be(StrongTag);
        gzip.Content.Headers.ContentEncoding.Should().Equal("gzip");
        gzip.Headers.ETag!.ToString().Should().Be("\"v1-ce-gzip\"");
    }

    [UnitTest]
    public async Task Get_IfNoneMatchCodedValidator_ReturnsNotModifiedWithTheSameValidator()
    {
        using var revalidation = await GetAsync("/strong", "gzip", ifNoneMatch: "\"v1-ce-gzip\"");

        revalidation.StatusCode.Should().Be(HttpStatusCode.NotModified);
        revalidation.Headers.ETag!.ToString().Should().Be("\"v1-ce-gzip\"");
    }

    [UnitTest]
    public async Task Get_WeakValidator_IsLeftUnchangedWhenCompressed()
    {
        using var gzip = await GetAsync("/weak", "gzip");

        gzip.Content.Headers.ContentEncoding.Should().Equal("gzip");
        gzip.Headers.ETag!.ToString().Should().Be(WeakTag);
    }

    [UnitTest]
    public async Task Put_IfMatchCodedValidator_ReachesTheHandlerUncoded()
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/strong");
        request.Headers.TryAddWithoutValidation("If-Match", "\"v1-ce-gzip\"");
        using var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static IResult Conditional(HttpContext context, string etag)
    {
        context.Response.Headers.ETag = etag;
        var bare = etag.StartsWith("W/", StringComparison.Ordinal) ? etag[2..] : etag;
        var candidates = context.Request.Headers.IfNoneMatch.ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(tag => tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag);
        return candidates.Contains(bare, StringComparer.Ordinal)
            ? Results.StatusCode(StatusCodes.Status304NotModified)
            : Results.Text(Payload, "text/plain");
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string coding, string? ifNoneMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(coding));
        if (ifNoneMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        }

        return await _client.SendAsync(request);
    }
}
