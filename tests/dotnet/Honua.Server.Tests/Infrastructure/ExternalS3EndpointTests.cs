// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class ExternalS3EndpointTests
{
    private const string Url = "https://127.0.0.1:9297";

    [UnitTest]
    public void FromEnvironment_NothingSet_ReturnsNullSoLocalStackStarts()
    {
        Assert.Null(ExternalS3Endpoint.FromEnvironment(Lookup()));
    }

    [UnitTest]
    public void FromEnvironment_UrlAndKeys_ReturnsEndpoint()
    {
        var endpoint = ExternalS3Endpoint.FromEnvironment(Lookup(Url, "key", "secret"));

        Assert.NotNull(endpoint);
        Assert.Equal(new Uri(Url), endpoint.ServiceUrl);
        Assert.Equal("key", endpoint.AccessKey);
        Assert.Equal("secret", endpoint.SecretKey);
    }

    [UnitTheory]
    [InlineData(Url, null, "secret")]
    [InlineData(Url, "key", null)]
    [InlineData(null, "key", "secret")]
    [InlineData(null, "key", null)]
    public void FromEnvironment_PartialConfiguration_Throws(string? url, string? accessKey, string? secretKey)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ExternalS3Endpoint.FromEnvironment(Lookup(url, accessKey, secretKey)));

        Assert.Contains(ExternalS3Endpoint.ServiceUrlEnv, error.Message, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("localhost:9000")]
    [InlineData("http//127.0.0.1:9000")]
    [InlineData("ftp://127.0.0.1:9000")]
    public void FromEnvironment_NotAnAbsoluteHttpUrl_Throws(string url)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ExternalS3Endpoint.FromEnvironment(Lookup(url, "key", "secret")));

        Assert.Contains("absolute http or https URL", error.Message, StringComparison.Ordinal);
    }

    private static Func<string, string?> Lookup(string? url = null, string? accessKey = null, string? secretKey = null)
    {
        var values = new Dictionary<string, string?>
        {
            [ExternalS3Endpoint.ServiceUrlEnv] = url,
            [ExternalS3Endpoint.AccessKeyEnv] = accessKey,
            [ExternalS3Endpoint.SecretKeyEnv] = secretKey,
        };
        return name => values.GetValueOrDefault(name);
    }
}
