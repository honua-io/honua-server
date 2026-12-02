// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Inference;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.UnitTests.Features.Geoprocessing.Inference;

[SecurityTest]
public sealed class ImageryInferenceHttpClientHandlerTests
{
    [UnitTest]
    public void AddGeoprocessing_ImageryInferenceHttpClient_DisablesRedirectsAndProxyInheritance()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeoprocessing(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var handler = UnwrapPrimaryHandler(provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(HttpImageryInferenceClient.HttpClientName));

        var sockets = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.UseProxy.Should().BeFalse();
        sockets.ConnectCallback.Should().BeNull();
    }

    [UnitTest]
    public async Task AddGeoprocessing_ImageryInferencePinOutboundDnsEnabled_ConfiguresPinnedDnsConnectorAndRejectsLoopback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Geoprocessing:ImageryInference:PinOutboundDns"] = "true",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGeoprocessing(configuration);
        using var provider = services.BuildServiceProvider();

        var handler = UnwrapPrimaryHandler(provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(HttpImageryInferenceClient.HttpClientName));

        var sockets = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.UseProxy.Should().BeFalse();
        sockets.ConnectCallback.Should().NotBeNull();

        using var client = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(HttpImageryInferenceClient.HttpClientName);
        var act = () => client.GetAsync(new Uri("http://127.0.0.1:1/"));

        await act.Should().ThrowAsync<HttpRequestException>()
            .WithMessage("*private, loopback, or unresolvable*");
    }

    private static HttpMessageHandler UnwrapPrimaryHandler(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        return handler;
    }
}
