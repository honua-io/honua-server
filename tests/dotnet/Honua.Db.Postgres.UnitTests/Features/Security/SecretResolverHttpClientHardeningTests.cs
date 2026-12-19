// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Honua.Db.Postgres.Tests.Features.Security;

[Collection("Security")]
[global::Xunit.Trait("Tier", "Fast")]
public sealed class SecretResolverHttpClientHardeningTests
{
    [SecurityTest]
    [UnitTheory]
    [InlineData("AwsSecretsManager")]
    [InlineData("AwsMetadata")]
    [InlineData("AzureKeyVault")]
    [InlineData("AzureManagedIdentityMetadata")]
    public void SecretResolverHttpClient_DisablesRedirectsAndSystemProxy(string clientName)
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddAwsSecretsManagerSupport(configuration);
        services.AddAzureKeyVaultSupport(configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(clientName);
        var builder = new TestHttpMessageHandlerBuilder(provider);
        foreach (var action in options.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        var handler = builder.PrimaryHandler.Should().BeOfType<SocketsHttpHandler>().Subject;
        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseProxy.Should().BeFalse();
    }

    private sealed class TestHttpMessageHandlerBuilder(IServiceProvider services) : HttpMessageHandlerBuilder
    {
        public override string? Name { get; set; }

        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();

        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];

        public override IServiceProvider Services { get; } = services;

        public override HttpMessageHandler Build() => PrimaryHandler;
    }
}
