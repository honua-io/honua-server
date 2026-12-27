// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Security;

[Collection("Security")]
[global::Xunit.Trait("Tier", "Fast")]
public class AwsSecretsManagerResolverEndpointValidationTests
{
    [Fact]
    public void GetSecretsEndpoint_RegionalPrivateDns_UsesHttps()
    {
        const string host = "vpce-example-demo.secretsmanager.us-east-1.vpce.amazonaws.com";
        Assert.Equal(new Uri($"https://{host}/"), AwsSecretsManagerResolver.GetSecretsEndpoint("us-east-1", host));
    }

    [Theory]
    [InlineData("secretsmanager.us-east-1.amazonaws.com")]
    [InlineData("vpce-example.secretsmanager.eu-west-1.vpce.amazonaws.com")]
    [InlineData("vpce-example.secretsmanager.us-east-1.vpce.amazonaws.com.example.org")]
    [InlineData("vpce-example.secretsmanager.us-east-1.vpce.amazonaws.com:443")]
    [InlineData("example.org/vpce-example.secretsmanager.us-east-1.vpce.amazonaws.com")]
    public void GetSecretsEndpoint_InvalidPrivateDns_RejectsEndpoint(string host)
    {
        Assert.Throws<InvalidOperationException>(() => AwsSecretsManagerResolver.GetSecretsEndpoint("us-east-1", host));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GetSecretsEndpoint_NullOrWhitespacePrivateDns_UsesRegionalPublicEndpoint(string? host)
    {
        Assert.Equal(
            new Uri("https://secretsmanager.us-east-1.amazonaws.com/"),
            AwsSecretsManagerResolver.GetSecretsEndpoint("us-east-1", host));
        Assert.Null(AwsSecretsManagerResolver.NormalizePrivateEndpointHost(host));
    }

    // Bootstrap (HttpClient-based) constructor: Program.cs's pre-build connection wiring
    // must resolve aws:secretsmanager: connection-string references before
    // WebApplicationBuilder.Build() runs, so it cannot pull the named resilient clients from an
    // IHttpClientFactory the way the DI-registered instance (used for the Postgres
    // DefaultConnection string) does. These tests only prove the bootstrap constructor produces a
    // working resolver for reference-recognition purposes — no network call is made.
    [Fact]
    public void BootstrapConstructor_ArnStyleSecretReference_CanResolveReturnsTrue()
    {
        using var secretsClient = new HttpClient();
        using var metadataClient = new HttpClient();
        var resolver = new AwsSecretsManagerResolver(
            secretsClient,
            metadataClient,
            NullLogger<AwsSecretsManagerResolver>.Instance);

        var canResolve = resolver.CanResolve("aws:secretsmanager:arn:aws:secretsmanager:us-east-1:123456789012:secret:demo-redis-abc123");

        Assert.True(canResolve);
        Assert.Equal("aws", resolver.ProviderName);
    }

    [Fact]
    public void BootstrapConstructor_NonAwsSecretReference_CanResolveReturnsFalse()
    {
        using var secretsClient = new HttpClient();
        using var metadataClient = new HttpClient();
        var resolver = new AwsSecretsManagerResolver(
            secretsClient,
            metadataClient,
            NullLogger<AwsSecretsManagerResolver>.Instance);

        var canResolve = resolver.CanResolve("localhost:6379");

        Assert.False(canResolve);
    }

    [SecurityTest]
    [Theory]
    [InlineData("http://169.254.170.2/v2/credentials")]
    [InlineData("http://169.254.170.23/v1/credentials")]
    [InlineData("http://127.0.0.1:8080/credentials")]
    [InlineData("https://localhost/credentials")]
    [InlineData("https://localhost./credentials")]
    [InlineData("https://sub.localhost./credentials")]
    [InlineData("http://[::1]/credentials")]
    [InlineData("http://[fd00:ec2::23]/credentials")]
    public void IsAllowedEcsCredentialsEndpoint_TrustedLocalEndpoints_ReturnsTrue(string uri)
    {
        var endpoint = new Uri(uri);

        var isAllowed = AwsSecretsManagerResolver.IsAllowedEcsCredentialsEndpoint(endpoint);

        Assert.True(isAllowed);
    }

    [SecurityTest]
    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/iam/security-credentials/")]
    [InlineData("http://203.0.113.10/credentials")]
    [InlineData("https://example.com/credentials")]
    [InlineData("ftp://127.0.0.1/credentials")]
    [InlineData("http://user:pass@127.0.0.1/credentials")]
    public void IsAllowedEcsCredentialsEndpoint_UntrustedEndpoints_ReturnsFalse(string uri)
    {
        var endpoint = new Uri(uri);

        var isAllowed = AwsSecretsManagerResolver.IsAllowedEcsCredentialsEndpoint(endpoint);

        Assert.False(isAllowed);
    }

    [Fact]
    public void ParseCredentials_NonStringExpiration_DoesNotThrowAndFallsBack()
    {
        var creds = AwsSecretsManagerResolver.ParseCredentials(
            """{"AccessKeyId":"AKIAEXAMPLE","SecretAccessKey":"secret-example","Expiration":1735689600}""");

        Assert.NotNull(creds);
        Assert.True(creds.ExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public void ParseCredentials_StringExpirationWithoutOffset_ParsesAsUtc()
    {
        var creds = AwsSecretsManagerResolver.ParseCredentials(
            """{"AccessKeyId":"AKIAEXAMPLE","SecretAccessKey":"secret-example","Expiration":"2026-06-01T12:00:00"}""");

        Assert.NotNull(creds);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), creds.ExpiresAt);
    }
}
