// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Caching;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcResponseCacheLinkTests : IAsyncLifetime
{
    private const string Items = "/ogc/features/collections/0/items";
    private const string Origin = "https://alpha.example.test/honua";
    private const string OtherOrigin = "https://bravo.example.test/edge";
    private readonly WebAppFixture _fixture;
    private int _reads;
    private string? _originDuringRead;

    public OgcResponseCacheLinkTests()
    {
        _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("Cache:Enabled", "true");
                builder.UseSetting("Cache:ResponseCachingEnabled", "true");
                builder.UseSetting("Cache:ResponseCachingAllowInMemoryFallback", "true");
                builder.UseSetting("OgcFeatures:IncludeFeatureLinks", "true");
            })
            .DecorateFeatureReaders(ObserveReads);
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        SetOrigin(Origin);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [InlineData("?f=json&limit=5", "?limit=5&f=json")]
    [InlineData("?f=geojson&properties=name,category", "?f=geojson&properties=name%2Ccategory")]
    public async Task GetItems_EquivalentQueryWithDifferentSelf_RequiresItsOwnETag(string first, string second)
    {
        var tag = await GetRepresentationAsync(Items + first, Origin);
        await AssertCachedAsync(Items + first, tag);
        var changed = await GetRepresentationAsync(Items + second, Origin, tag);
        await AssertCachedAsync(Items + second, changed);
        await AssertCachedAsync(Items + first, tag);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_PublicOriginChangesDuringRead_BindsLinksAndETagToLookupOrigin()
    {
        const string path = Items + "?f=json&limit=2";
        _originDuringRead = OtherOrigin;
        var first = await GetRepresentationAsync(path, Origin);
        var second = await GetRepresentationAsync(path, OtherOrigin, first);
        await AssertOriginCachesAsync(path, first, second);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_PublicOriginChangesDuringRead_BindsLinksToOriginAndETagToFeatureVersion()
    {
        const string path = Items + "/1?f=json";
        _originDuringRead = OtherOrigin;
        var first = await GetRepresentationAsync(path, Origin);
        var second = await GetRepresentationAsync(path, OtherOrigin);
        second.Should().Be(first, "both origins expose the same feature version for conditional writes");
        await AssertOriginCachesAsync(path, first, second);
    }

    private async Task AssertOriginCachesAsync(string path, EntityTagHeaderValue first, EntityTagHeaderValue second)
    {
        await AssertCachedAsync(path, second, OtherOrigin);
        SetOrigin(Origin);
        await AssertCachedAsync(path, first);

        await InvalidateFixtureResponsesAsync();
        await AssertCacheMissAsync(path, Origin);
        SetOrigin(OtherOrigin);
        await AssertCacheMissAsync(path, OtherOrigin);
    }

    private async Task InvalidateFixtureResponsesAsync()
    {
        // HTTP reads are scoped to the fixture schema by TestSchemaMiddleware.
        var previous = SchemaContext.AmbientCurrentSchema;
        var schema = new SchemaContext { CurrentSchema = _fixture.CurrentSchema };
        try
        {
            var cache = _fixture.Services.GetRequiredService<IResponseCache>();
            await cache.RemoveByPatternAsync(ResponseCacheUtilities.BuildOgcPattern());
        }
        finally
        {
            schema.CurrentSchema = previous;
        }
    }

    private async Task AssertCacheMissAsync(string path, string origin)
    {
        var before = _reads;
        await GetRepresentationAsync(path, origin);
        _reads.Should().BeGreaterThan(before, "OGC invalidation must still evict every origin");
    }

    private async Task<EntityTagHeaderValue> GetRepresentationAsync(
        string path, string origin, EntityTagHeaderValue? previous = null)
    {
        using var response = await SendAsync(path, previous);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        response.Headers.ETag.Should().NotBeNull().And.NotBe(previous);

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        AssertLinkOrigin(root, origin);
        root.GetProperty("links")[0].GetProperty("href").GetString().Should().Be(origin + path);
        if (root.TryGetProperty("features", out var features))
        {
            features.GetArrayLength().Should().BePositive();
            foreach (var feature in features.EnumerateArray())
            {
                AssertLinkOrigin(feature, origin);
            }
        }

        return response.Headers.ETag!;
    }

    private static void AssertLinkOrigin(JsonElement resource, string origin)
    {
        var links = resource.GetProperty("links");
        links.GetArrayLength().Should().BePositive();
        foreach (var link in links.EnumerateArray())
        {
            link.GetProperty("href").GetString().Should().StartWith(origin + "/ogc/");
        }
    }

    private async Task AssertCachedAsync(string path, EntityTagHeaderValue tag, string origin = Origin)
    {
        var before = _reads;
        before.Should().BePositive();
        var cached = await GetRepresentationAsync(path, origin);
        cached.Should().Be(tag);
        using var response = await SendAsync(path, tag);
        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        response.Headers.ETag.Should().Be(tag);
        _reads.Should().Be(before, "a cache hit must not read the features again");
    }

    private async Task<HttpResponseMessage> SendAsync(string path, EntityTagHeaderValue? tag)
    {
        using var client = _fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (tag is not null)
        {
            request.Headers.IfNoneMatch.Add(tag);
        }

        return await client.SendAsync(request);
    }

    private IFeatureReader ObserveReads(IFeatureReader inner)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OnRead();
                return inner.QueryAsync(call.ArgAt<int>(0), call.ArgAt<FeatureQuery>(1), call.ArgAt<CancellationToken>(2));
            });
        reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OnRead();
                return inner.GetAsync(call.ArgAt<int>(0), call.ArgAt<long>(1), call.ArgAt<CancellationToken>(2));
            });
        return reader;
    }

    private void OnRead()
    {
        Interlocked.Increment(ref _reads);
        if (Interlocked.Exchange(ref _originDuringRead, null) is { } origin)
        {
            SetOrigin(origin);
        }
    }

    private void SetOrigin(string origin)
        => _fixture.Services.GetRequiredService<IConfiguration>()["Public:BaseUrl"] = origin;
}
