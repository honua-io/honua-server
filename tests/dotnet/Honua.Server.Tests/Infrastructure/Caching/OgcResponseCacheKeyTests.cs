// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Caching;

[Collection("Unit")]
public sealed class OgcResponseCacheKeyTests
{
    [UnitTest]
    public void BuildOgcCollectionKey_EmptyQuery_RejectsLegacyKeysAndKeepsTheInvalidationPrefix()
    {
        var request = CreateRequest(string.Empty);
        var key = Key(request);
        key.Should().MatchRegex("^response:query:ogc:collection:pub-roads:[0-9a-f]{64}$");
        key.Should().Be(Key(request));
        var canonicalHash = ResponseCacheUtilities.BuildODataLayerKey(0, publicationId: null, request)[^64..];
        key.Should().NotEndWith(canonicalHash);
        ResponseCacheUtilities.BuildFeatureServerKey("roads", 0, request).Should().EndWith(canonicalHash);
    }

    [UnitTest]
    public void BuildOgcCollectionKey_DistinctWireQueries_OnlyOgcDistinguishesEquivalentParameterSets()
    {
        var first = CreateRequest("?f=json&sortby=road+name");
        var reordered = CreateRequest("?sortby=road+name&f=json");
        var encoded = CreateRequest("?f=json&sortby=road%20name");
        foreach (var other in new[] { reordered, encoded })
        {
            Key(first).Should().NotBe(Key(other));
            ResponseCacheUtilities.BuildFeatureServerKey("roads", 0, first)
                .Should().Be(ResponseCacheUtilities.BuildFeatureServerKey("roads", 0, other));
            ResponseCacheUtilities.BuildODataLayerKey(0, publicationId: null, first)
                .Should().Be(ResponseCacheUtilities.BuildODataLayerKey(0, publicationId: null, other));
        }
    }

    [UnitTest]
    public void BuildOgcCollectionKey_PublicBaseUrlHostAndPathBase_AreIndependentDimensions()
    {
        var request = CreateRequest("?f=json");
        var first = Key(request);
        ResponseCacheUtilities.BuildOgcCollectionKey("pub-roads", request, "https://api.example.test/other")
            .Should().NotBe(first);

        request.Host = new HostString("proxy.example.test");
        Key(request).Should().NotBe(first);
        request.Host = new HostString("api.example.test");
        request.PathBase = "/different";
        Key(request).Should().NotBe(first);
    }

    [UnitTest]
    public void BuildOgcCollectionKey_HeaderDelimiterAndTenant_AreIndependentDimensions()
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("north");
        using var services = new ServiceCollection().AddSingleton(tenant).BuildServiceProvider();
        var request = CreateRequest("?f=json");
        request.HttpContext.RequestServices = services;
        request.Headers.Accept = "a|b";
        request.Headers["Prefer"] = "c";
        var first = Key(request);

        request.Headers.Accept = "a";
        request.Headers["Prefer"] = "b|c";
        var second = Key(request);
        second.Should().NotBe(first);
        tenant.TenantId.Returns("south");
        Key(request).Should().NotBe(second);

        tenant.TenantId.Returns((string?)null);
        var anonymous = Key(request);
        tenant.TenantId.Returns("<none>");
        Key(request).Should().NotBe(anonymous);
    }

    private static string Key(HttpRequest request)
        => ResponseCacheUtilities.BuildOgcCollectionKey("pub-roads", request, "https://api.example.test/edge");

    private static HttpRequest CreateRequest(string query)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = HttpMethods.Get;
        request.Scheme = "https";
        request.Host = new HostString("api.example.test");
        request.PathBase = "/edge";
        request.Path = "/ogc/features/collections/roads/items";
        request.QueryString = new QueryString(query);
        return request;
    }
}
