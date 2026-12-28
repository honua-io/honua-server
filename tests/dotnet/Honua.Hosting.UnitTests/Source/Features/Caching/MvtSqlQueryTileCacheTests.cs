// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Hosting.UnitTests.Features.Caching;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class MvtSqlQueryTileCacheTests
{
    [UnitTest]
    public void BuildObjectKey_SqlQueryParamsFingerprint_SeparatesEntriesAndKeepsEmptyKeyUnchanged()
    {
        var baseline = CreateParts();
        var explicitEmpty = CreateParts() with { SqlQueryParamsFingerprint = string.Empty };
        var paramsA = CreateParts() with
        {
            SqlQueryParamsFingerprint = SqlQueryParameterValues.FromDictionary(
                new Dictionary<string, string> { ["min_pop"] = "100" }).ComputeFingerprint()
        };
        var paramsB = CreateParts() with
        {
            SqlQueryParamsFingerprint = SqlQueryParameterValues.FromDictionary(
                new Dictionary<string, string> { ["min_pop"] = "200" }).ComputeFingerprint()
        };
        var delimiterVariant = CreateParts() with
        {
            SqlQueryParamsFingerprint = "7:min_pop=3:100|sqlparams:9:forged"
        };

        var options = new CloudStorageOptions { Enabled = true };
        var keyBaseline = MvtTileCache.BuildObjectKey(options, baseline);
        var keyEmpty = MvtTileCache.BuildObjectKey(options, explicitEmpty);
        var keyA = MvtTileCache.BuildObjectKey(options, paramsA);
        var keyB = MvtTileCache.BuildObjectKey(options, paramsB);
        var keyDelimiter = MvtTileCache.BuildObjectKey(options, delimiterVariant);

        keyBaseline.Should().Be(keyEmpty);
        new[] { keyBaseline, keyA, keyB, keyDelimiter }
            .Distinct(StringComparer.Ordinal)
            .Should()
            .HaveCount(4);
    }

    [UnitTest]
    public void IsCacheableQuery_SqlQueryParametersOnly_RemainsCacheableBecauseFingerprintIsKeyed()
    {
        var query = new FeatureQuery
        {
            SqlQueryParameters = SqlQueryParameterValues.FromDictionary(
                new Dictionary<string, string> { ["min_pop"] = "500" })
        };

        MvtTileCache.IsCacheableQuery(query).Should().BeTrue();
    }

    [UnitTest]
    public async Task OutputCacheBasePolicy_QueryString_VariesByViewParams()
    {
        var services = new ServiceCollection();
        OutputCachingRegistration.ConfigureOutputCaching(services, new ConfigurationBuilder().Build());

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<OutputCacheOptions>>().Value;
        var basePolicies = (IList<IOutputCachePolicy>)typeof(OutputCacheOptions)
            .GetProperty("BasePolicies", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(options)!;

        var contextA = CreateCacheContext(provider, "?viewparams=min_pop:100");
        var contextB = CreateCacheContext(provider, "?viewparams=min_pop:200");

        foreach (var policy in basePolicies)
        {
            await policy.CacheRequestAsync(contextA, CancellationToken.None);
            await policy.CacheRequestAsync(contextB, CancellationToken.None);
        }

        contextA.CacheVaryByRules.VaryByValues["query"].Should().Be("?viewparams=min_pop:100");
        contextB.CacheVaryByRules.VaryByValues["query"].Should().Be("?viewparams=min_pop:200");
        contextA.CacheVaryByRules.VaryByValues["query"]
            .Should()
            .NotBe(contextB.CacheVaryByRules.VaryByValues["query"]);
    }

    private static OutputCacheContext CreateCacheContext(IServiceProvider provider, string queryString)
    {
        var http = new DefaultHttpContext { RequestServices = provider };
        http.Request.QueryString = new QueryString(queryString);
        return new OutputCacheContext { HttpContext = http };
    }

    private static MvtTileCacheKeyParts CreateParts()
        => new()
        {
            ServiceKey = "svc",
            MatrixSetId = "WebMercatorQuad",
            MetadataEtag = "\"etag-1\"",
            Generation = 1,
            ScopeKey = "t:n|s:n",
            LayerKey = "cities",
            StorageLayerId = 1,
            Z = 5,
            X = 10,
            Y = 12
        };
}
