// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using NSubstitute;
using NSubstitute.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcItemsOriginTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("OgcFeatures:IncludeFeatureLinks", "true");
            builder.ConfigureAppConfiguration((_, config) => config.Add(new ReloadingBaseUrl()));
        });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_MaterializedLinks_ShareOnePublicBaseUrlPerResponse()
    {
        var first = await GetLinksAsync();
        var second = await GetLinksAsync();
        second.BaseUrl.Should().NotBe(first.BaseUrl);
        second.ETag.Should().NotBe(first.ETag);
    }

    private async Task<(string BaseUrl, string ETag)> GetLinksAsync()
    {
        const string collection = "/ogc/features/collections/0";
        const string path = collection + "/items?f=json&limit=5&bbox=-123,37,-122,38";
        using var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag.Should().NotBeNull();

        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var links = body.RootElement.GetProperty("links").EnumerateArray().ToArray();
        var self = links[0].GetProperty("href").GetString()!;
        self.Should().StartWith("https://example.test/rev-").And.EndWith(path);
        var baseUrl = self[..^path.Length];
        links[^1].GetProperty("rel").GetString().Should().Be("http://www.opengis.net/def/rel/ogc/1.0/queryables");
        links[^1].GetProperty("href").GetString().Should().Be(baseUrl + collection + "/queryables");
        var features = body.RootElement.GetProperty("features");
        features.GetArrayLength().Should().BePositive();
        foreach (var feature in features.EnumerateArray())
        {
            var featureLinks = feature.GetProperty("links");
            featureLinks.GetArrayLength().Should().BePositive();
            foreach (var link in featureLinks.EnumerateArray())
            {
                link.GetProperty("href").GetString().Should().StartWith(baseUrl + collection);
            }
        }

        return (baseUrl, response.Headers.ETag!.Tag);
    }

    // Simulate a public URL reload between any two reads without racing a background task.
    private sealed class ReloadingBaseUrl : IConfigurationSource
    {
        private int _revision;

        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            var provider = Substitute.ForPartsOf<MemoryConfigurationProvider>(new MemoryConfigurationSource());
            provider.Configure().TryGet(
                Arg.Is<string>(key => string.Equals(key, "Public:BaseUrl", StringComparison.OrdinalIgnoreCase)),
                out Arg.Any<string?>()).Returns(call =>
                {
                    call[1] = $"https://example.test/rev-{Interlocked.Increment(ref _revision)}/";
                    return true;
                });
            return provider;
        }
    }
}
