// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Honua.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

// An admin-keyed test host whose remote import sources are answered by RemoteSourceHandler.
internal static class UploadRequestTestHost
{
    public const string Upload = "/api/v1/admin/import/upload";
    public const string UploadUrl = "/api/v1/admin/import/upload-url";
    public const string PreviewUrl = "/api/v1/admin/import/preview-url";
    public const string UploadObject = "/api/v1/admin/import/upload-object";
    public const string TilePackage = "/api/v1/admin/import/tile-package";
    public const string Raster = "/api/v1/admin/import/raster";

    public static async Task<WebAppFixture> StartAsync(Action<IServiceCollection>? configure = null)
    {
        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.AddSingleton<IHttpClientFactory>(new RemoteSourceClientFactory());
                configure?.Invoke(services);
            })
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            });
        await fixture.InitializeAsync();
        fixture.Client.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.SharedAdminPassword);
        return fixture;
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "MultipartFormDataContent owns and disposes its parts.")]
    public static MultipartFormDataContent Form(string fileName, string content, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue(fileName.EndsWith(".csv", StringComparison.Ordinal) ? "text/csv" : "application/geo+json");
        form.Add(file, "file", fileName);
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        return form;
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "MultipartFormDataContent owns and disposes its parts.")]
    public static void AddLoadMode(this MultipartFormDataContent form, string loadMode) => form.Add(new StringContent(loadMode), "LoadMode");

    public static string? ProblemDetail(string problemBody)
    {
        using var problem = JsonDocument.Parse(problemBody);
        return problem.RootElement.GetProperty("detail").GetString();
    }

    public static string GeoJson(int features)
        => "{\"type\":\"FeatureCollection\",\"features\":["
           + string.Join(',', Enumerable.Range(0, features).Select(index =>
               $"{{\"type\":\"Feature\",\"geometry\":{{\"type\":\"Point\",\"coordinates\":[-157.8{index},21.3]}},\"properties\":{{\"name\":\"p{index}\"}}}}"))
           + "]}";

    private sealed class RemoteSourceClientFactory : IHttpClientFactory
    {
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned HttpClient owns and disposes its handler.")]
        public HttpClient CreateClient(string name) => new(new RemoteSourceHandler(), disposeHandler: true);
    }

    // The source path names the failure the handler plays back.
    private sealed class RemoteSourceHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("refused", StringComparison.Ordinal))
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (10.1.2.3:443)", new SocketException(111));
            }

            if (path.Contains("tls", StringComparison.Ordinal))
            {
                throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established.", new AuthenticationException());
            }

            if (path.Contains("timeout", StringComparison.Ordinal))
            {
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());
            }

            var body = path.Contains("midfail", StringComparison.Ordinal)
                ? new TruncatedStream(Encoding.UTF8.GetBytes(GeoJson(200)), 4096)
                : new MemoryStream(Encoding.UTF8.GetBytes(GeoJson(1)));
            var content = new StreamContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/geo+json");
            return Task.FromResult<HttpResponseMessage>(new CallerOwnedHttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    // Serves the first bytes of a body, then fails the way a dropped connection does.
    private sealed class TruncatedStream(byte[] content, int failAfter) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count)
            => Position >= failAfter
                ? throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.")
                : base.Read(buffer, offset, (int)Math.Min(count, failAfter - Position));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position >= failAfter
                ? throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.")
                : base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, failAfter - Position)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}

internal sealed record ImportClient(HttpClient Client, string? IdempotencyKey = null)
{
    public async Task<HttpResponseMessage> PostAsync(string path, HttpContent content, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        if (IdempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", IdempotencyKey);
        }

        return await Client.SendAsync(request, cancellationToken);
    }
}
