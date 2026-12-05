// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class SlowUploadPreviewTests : IAsyncLifetime
{
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(10);
    private const int UploadChunks = 24;
    private static readonly TimeSpan _delayPerChunk = TimeSpan.FromMilliseconds(500);

    private readonly WebAppFixture _fixture = new WebAppFixture().ConfigureServices(services =>
        services.PostConfigure<LimitsOptions>(limits => limits.Connections.RequestTimeout = _requestTimeout));

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/preview")]
    public async Task Preview_UploadSlowerThanTheRequestTimeout_PreviewsOnceTheFileArrives()
    {
        using var form = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes(
            """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"name":"Honolulu"}}]}"""));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/geo+json");
        form.Add(fileContent, "file", "points.geojson");
        var body = await form.ReadAsByteArrayAsync();
        using var slowBody = new StreamContent(new SlowReadStream(body, body.Length / UploadChunks + 1, _delayPerChunk));
        slowBody.Headers.ContentType = form.Headers.ContentType;

        using var response = await _fixture.Client.PostAsync("/api/v1/admin/import/preview", slowBody);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        responseBody.Should().Contain("Honolulu");
    }

    private sealed class SlowReadStream(byte[] content, int chunkBytes, TimeSpan delayPerChunk) : MemoryStream(content, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delayPerChunk, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkBytes)], cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
