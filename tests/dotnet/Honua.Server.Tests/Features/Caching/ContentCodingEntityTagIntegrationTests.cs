// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Caching;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
public sealed class ContentCodingEntityTagIntegrationTests : IAsyncLifetime
{
    private const string ItemsPath = "/ogc/features/collections/0/items?limit=2";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_GzipAndIdentity_CarryDifferentStrongValidators()
    {
        using var client = _fixture.CreateClient();

        using var identity = await SendAsync(client, "identity");
        using var gzip = await SendAsync(client, "gzip");

        identity.StatusCode.Should().Be(HttpStatusCode.OK);
        gzip.StatusCode.Should().Be(HttpStatusCode.OK);
        gzip.Content.Headers.ContentEncoding.Should().Equal("gzip");
        identity.Content.Headers.ContentEncoding.Should().BeEmpty();
        var identityTag = identity.Headers.ETag;
        var gzipTag = gzip.Headers.ETag;
        identityTag.Should().NotBeNull();
        gzipTag.Should().NotBeNull();
        identityTag!.IsWeak.Should().BeFalse();
        gzipTag!.IsWeak.Should().BeFalse();
        gzipTag.Tag.Should().NotBe(identityTag.Tag);
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_IfNoneMatchWithEitherValidator_ReturnsNotModified()
    {
        using var client = _fixture.CreateClient();
        using var identity = await SendAsync(client, "identity");
        using var gzip = await SendAsync(client, "gzip");

        using var identityRevalidation = await SendAsync(client, "identity", identity.Headers.ETag!);
        using var gzipRevalidation = await SendAsync(client, "gzip", gzip.Headers.ETag!);

        identityRevalidation.StatusCode.Should().Be(HttpStatusCode.NotModified);
        identityRevalidation.Headers.ETag.Should().Be(identity.Headers.ETag);
        gzipRevalidation.StatusCode.Should().Be(HttpStatusCode.NotModified);
        gzipRevalidation.Headers.ETag.Should().Be(gzip.Headers.ETag);
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string coding, EntityTagHeaderValue? ifNoneMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ItemsPath);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/geo+json"));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(coding));
        if (ifNoneMatch is not null)
        {
            request.Headers.IfNoneMatch.Add(ifNoneMatch);
        }

        return await client.SendAsync(request);
    }
}
