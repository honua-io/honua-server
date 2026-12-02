// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.StudioAiProxy;
using Honua.TestKit.Attributes;
using Honua.TestKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.StudioAiProxy;

[Protocol(TestProtocols.TestQuality)]
public sealed class StudioAiProxyConfigurationTests
{
    [UnitTest]
    public void Validate_DisabledFeature_SkipsAllProviderValidation()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = new StudioAiProxyConfiguration { Enabled = false };

        var result = validator.Validate(name: null, options);

        result.Succeeded.Should().BeTrue();
    }

    [UnitTest]
    public void Validate_EnabledWithNoProviders_Fails()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = new StudioAiProxyConfiguration { Enabled = true, DefaultProvider = "claude" };

        var result = validator.Validate(name: null, options);

        result.Failed.Should().BeTrue();
    }

    [UnitTest]
    public void Validate_DefaultProviderNotAmongDeclaredProviders_Fails()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = new StudioAiProxyConfiguration
        {
            Enabled = true,
            DefaultProvider = "missing",
            Providers =
            {
                ["claude"] = new StudioAiProxyProviderOptions
                {
                    Kind = StudioAiProxyConfiguration.AnthropicKind,
                    Endpoint = "https://api.anthropic.com",
                    Model = "claude-sonnet-4-5"
                }
            }
        };

        var result = validator.Validate(name: null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("missing");
    }

    [UnitTest]
    public void Validate_UnknownAdapterKind_Fails()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = ConfigWith("weird", new StudioAiProxyProviderOptions
        {
            Kind = "not-a-real-kind",
            Endpoint = "https://example.com",
            Model = "some-model"
        });

        var result = validator.Validate(name: null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("not-a-real-kind");
    }

    [UnitTest]
    public void Validate_AnthropicProvider_RequiresHttps()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = ConfigWith("claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.AnthropicKind,
            Endpoint = "http://api.anthropic.com", // plain HTTP -- rejected for the hosted API shape
            Model = "claude-sonnet-4-5"
        });

        var result = validator.Validate(name: null, options);

        result.Failed.Should().BeTrue();
    }

    [UnitTest]
    public void Validate_OpenAiProvider_AllowsPlainHttpLocalEndpoint()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = ConfigWith("local-vllm", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.OpenAiKind,
            Endpoint = "http://localhost:8000/v1",
            Model = "Qwen2.5-32B-Instruct"
        });

        var result = validator.Validate(name: null, options);

        result.Succeeded.Should().BeTrue(because: "a local OpenAI-compatible endpoint (Ollama/vLLM) need not be HTTPS");
    }

    [UnitTheory]
    [InlineData("http://127.0.0.1:8000/v1", true)]
    [InlineData("http://[::1]:8000/v1", true)]
    [InlineData("https://provider.example/v1", true)]
    [InlineData("http://provider.example/v1", false)]
    [InlineData("http://10.0.0.5:8000/v1", false)]
    [InlineData("http://localhost.provider.example/v1", false)]
    [InlineData("http://localhost@provider.example/v1", false)]
    [InlineData("ftp://localhost/v1", false)]
    [InlineData("/v1", false)]
    public void Validate_OpenAiProvider_RequiresHttpsExceptLoopback(string endpoint, bool allowed)
    {
        var options = ConfigWith("model", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.OpenAiKind,
            Endpoint = endpoint,
            Model = "model"
        });

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Succeeded.Should().Be(allowed);
    }

    [UnitTest]
    public async Task AddStudioAiProxy_Transient503_SendsOneActualModelPost()
    {
        await using var endpoint = new LoopbackModelEndpoint();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStudioAiProxy(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("studio-ai-proxy");
        using var content = new StringContent("model request");
        using var response = await client.PostAsync(endpoint.Address, content);
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.ServiceUnavailable);
        endpoint.Requests.Should().Be(1, "a transient model POST must not be silently retried under one permit");
    }

    [UnitTest]
    public async Task AddStudioAiProxy_RepeatedFailureResponses_DoNotTripSharedCircuitBreakerAndDisableDefaultClientTimeout()
    {
        await using var endpoint = new LoopbackModelEndpoint();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStudioAiProxy(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("studio-ai-proxy");

        client.Timeout.Should().Be(Timeout.InfiniteTimeSpan,
            "per-provider TimeoutSeconds is the sole timeout authority");

        for (var i = 0; i < 5; i++)
        {
            using var content = new StringContent("model request");
            using var response = await client.PostAsync(endpoint.Address, content);
            response.StatusCode.Should().Be(System.Net.HttpStatusCode.ServiceUnavailable);
        }

        endpoint.Requests.Should().Be(5, "transient provider failures must never open a shared cross-tenant circuit breaker");
    }

    [UnitTest]
    public void AddStudioAiProxy_ProviderHttpClient_DoesNotFollowRedirectsOrInheritProxy()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStudioAiProxy(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler("studio-ai-proxy");
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        var sockets = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.UseProxy.Should().BeFalse();
        sockets.ConnectCallback.Should().BeNull();
    }

    [UnitTest]
    public async Task AddStudioAiProxy_WhenPinOutboundDnsEnabled_ConfiguresPinnedDnsConnectorAndRejectsLoopback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StudioAiProxy:PinOutboundDns"] = "true",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStudioAiProxy(configuration);
        using var provider = services.BuildServiceProvider();
        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler("studio-ai-proxy");
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        var sockets = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.UseProxy.Should().BeFalse();
        sockets.ConnectCallback.Should().NotBeNull();

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("studio-ai-proxy");
        var act = () => client.GetAsync(new Uri("http://127.0.0.1:1/"));

        await act.Should().ThrowAsync<HttpRequestException>()
            .WithMessage("*private, loopback, or unresolvable*");
    }

    [UnitTest]
    public void Validate_BedrockProvider_NeedsOnlyAModelId()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = ConfigWith("bedrock-claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.BedrockKind,
            Model = "us.anthropic.claude-sonnet-4-5-20250929-v1:0",
            Region = "us-west-2"
            // No Endpoint, no ApiKey.
        });

        var result = validator.Validate(name: null, options);

        result.Succeeded.Should().BeTrue(because: "Bedrock uses the AWS credential chain, not an endpoint/key");
    }

    [UnitTest]
    public void Validate_BedrockProvider_WithoutModel_Fails()
    {
        var validator = new StudioAiProxyConfigurationValidator();
        var options = ConfigWith("bedrock-claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.BedrockKind,
            Region = "us-west-2"
        });

        var result = validator.Validate(name: null, options);

        result.Failed.Should().BeTrue();
    }

    [UnitTest]
    public void GetProvider_ReturnsConfiguredProviderByName()
    {
        var options = new StudioAiProxyConfiguration
        {
            Providers =
            {
                ["claude"] = new StudioAiProxyProviderOptions { Kind = StudioAiProxyConfiguration.AnthropicKind }
            }
        };

        options.GetProvider("claude").Should().NotBeNull();
        options.GetProvider("CLAUDE").Should().NotBeNull("provider names are case-insensitive");
        options.GetProvider("missing").Should().BeNull();
    }

    [UnitTest]
    public void Validate_InvalidOverlapKeys_FailStartupValidation()
    {
        var options = ConfigWith("claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.AnthropicKind,
            Endpoint = "https://api.anthropic.com",
            Model = "claude-sonnet-4-5"
        });
        options.TranscriptSigning.KeyId = "active";
        options.TranscriptSigning.PrivateKeyReference = "env://SIGNING_KEY";
        options.TranscriptSigning.OverlapKeys =
        [
            new() { KeyId = "", PublicKey = "not-base64" },
            new() { KeyId = "active", PublicKey = Convert.ToBase64String(new byte[31]) },
            new()
            {
                KeyId = "rotation",
                PublicKey = Convert.ToBase64String(new byte[32]),
                NotBefore = new DateTimeOffset(2026, 8, 30, 0, 0, 0, TimeSpan.Zero),
                NotAfter = new DateTimeOffset(2026, 8, 29, 0, 0, 0, TimeSpan.Zero)
            }
        ];

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("KeyId is required and cannot be empty");
        result.FailureMessage.Should().Contain("valid Base64");
        result.FailureMessage.Should().Contain("duplicated");
        result.FailureMessage.Should().Contain("decode to 32 bytes");
        result.FailureMessage.Should().Contain("NotBefore must be earlier than NotAfter");
    }

    [UnitTest]
    public void Validate_OverlapKeyWithoutCompleteWindow_FailsStartupValidation()
    {
        var options = ConfigWith("claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.AnthropicKind,
            Endpoint = "https://api.anthropic.com",
            Model = "claude-sonnet-4-5"
        });
        options.TranscriptSigning.KeyId = "active";
        options.TranscriptSigning.PrivateKeyReference = "secret://transcript-signing-key";
        options.TranscriptSigning.OverlapKeys =
        [
            new()
            {
                KeyId = "previous",
                PublicKey = Convert.ToBase64String(new byte[32]),
                NotAfter = new DateTimeOffset(2026, 9, 15, 0, 0, 0, TimeSpan.Zero)
            }
        ];

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("NotBefore is required to define the rotation overlap window");
    }

    [UnitTheory]
    [InlineData("aws:secretsmanager:honua/certification/transcript-signing")]
    [InlineData("aws:secretsmanager:arn:aws:secretsmanager:us-east-1:123456789012:secret:signer-AbCdEf")]
    [InlineData("aws:secretsmanager:honua/signer?versionId=12345678-1234-1234-1234-123456789012")]
    [InlineData("AWS:SecretsManager:honua/signer?versionStage=AWSCURRENT")]
    [InlineData("env://SIGNING_KEY")]
    [InlineData("secret://transcript-signing-key")]
    public void Validate_TranscriptSigningSecretReference_AcceptsSupportedReference(string reference)
    {
        var options = ConfigWith("bedrock", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.BedrockKind,
            Model = "configured-model"
        });
        options.TranscriptSigning.KeyId = "active";
        options.TranscriptSigning.PrivateKeyReference = reference;

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Succeeded.Should().BeTrue(result.FailureMessage);
    }

    [UnitTheory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("aws:secretsmanager:")]
    [InlineData("aws:secretsmanager:?versionId=12345678-1234-1234-1234-123456789012")]
    [InlineData("aws:secretsmanager: signer")]
    [InlineData("aws:secretsmanager:signer\n")]
    [InlineData("aws:other-service:signer")]
    public void Validate_TranscriptSigningInlineOrMalformedReference_Fails(string reference)
    {
        var options = ConfigWith("bedrock", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.BedrockKind,
            Model = "configured-model"
        });
        options.TranscriptSigning.KeyId = "active";
        options.TranscriptSigning.PrivateKeyReference = reference;

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("must be a secret reference, not inline key material");
    }

    [UnitTest]
    public void Validate_AllowedModelsContainingDefaultModel_Succeeds()
    {
        var options = ConfigWith("claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.AnthropicKind,
            Endpoint = "https://api.anthropic.com",
            Model = "claude-sonnet-4-5",
            AllowedModels = ["claude-sonnet-4-5", "claude-haiku-4-5"]
        });

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Succeeded.Should().BeTrue(result.FailureMessage);
    }

    [UnitTest]
    public void Validate_AllowedModelsWithBlankEntry_Fails()
    {
        var options = ConfigWith("claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.AnthropicKind,
            Endpoint = "https://api.anthropic.com",
            Model = "claude-sonnet-4-5",
            AllowedModels = ["claude-sonnet-4-5", " "]
        });

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("AllowedModels");
    }

    [UnitTest]
    public void Validate_AllowedModelsExcludingDefaultModel_Fails()
    {
        var options = ConfigWith("claude", new StudioAiProxyProviderOptions
        {
            Kind = StudioAiProxyConfiguration.AnthropicKind,
            Endpoint = "https://api.anthropic.com",
            Model = "claude-sonnet-4-5",
            AllowedModels = ["claude-haiku-4-5"]
        });

        var result = new StudioAiProxyConfigurationValidator().Validate(name: null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("AllowedModels");
    }

    private static StudioAiProxyConfiguration ConfigWith(string name, StudioAiProxyProviderOptions provider) => new()
    {
        Enabled = true,
        DefaultProvider = name,
        Providers = { [name] = provider }
    };
}
