// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Ai.Signing;
using Honua.Ai.StudioAiProxy.Abstractions;
using Honua.Ai.StudioAiProxy.Adapters.Bedrock;
using Honua.Ai.StudioAiProxy.Adapters;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Security.Admission;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.StudioAiProxy;

internal static class StudioAiProxyServiceCollectionExtensions
{
    private static readonly PinnedDnsFailureMessages PinnedConnectionFailures = new(
        "Studio AI provider host resolves to a private, loopback, or unresolvable network address, which is not allowed.",
        "Unable to establish a connection to the Studio AI provider host.");

    public static IServiceCollection AddStudioAiProxy(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAiExecutionAdmission(configuration);
        var section = configuration.GetSection(StudioAiProxyConfiguration.SectionName);

        services.AddOptions<StudioAiProxyConfiguration>()
            .Bind(section)
            .PostConfigure(options =>
            {
                // Per-provider API-key environment fallback (e.g. HONUA_STUDIOAI_MYPROVIDER_API_KEY).
                foreach (var (name, provider) in options.Providers)
                {
                    if (!string.IsNullOrWhiteSpace(provider.ApiKey))
                    {
                        continue;
                    }

                    var envKey = Environment.GetEnvironmentVariable(StudioAiProxyApiKeyResolver.EnvVarName(name));
                    if (!string.IsNullOrWhiteSpace(envKey))
                    {
                        provider.ApiKey = envKey;
                        provider.ApiKeyFromEnvironment = true;
                    }
                }
            })
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<StudioAiProxyConfiguration>, StudioAiProxyConfigurationValidator>();

        // Per-provider TimeoutSeconds (up to 600s) is the sole timeout authority; avoid both
        // the default 100s HttpClient.Timeout and a shared cross-tenant circuit breaker.
        var pinOutboundDns = section.GetValue("PinOutboundDns", defaultValue: false);
        services.AddHttpClient("studio-ai-proxy", static client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => pinOutboundDns
                ? CreatePinnedDnsHandler()
                : PinnedDnsConnector.CreateDirectHandler());
        services.TryAddSingleton<StudioAiProxyApiKeyResolver>();
        services.TryAddSingleton(TimeProvider.System);
        if (section.GetValue<string>("TranscriptSigning:KeyArn") is { Length: > 0 } keyArn
            && AwsKmsMlDsaSigningKey.IsKeyArn(keyArn))
        {
            services.TryAddSingleton<IManagedMlDsaSigningKey>(_ => AwsKmsMlDsaSigningKey.Create(keyArn));
        }
        services.TryAddSingleton<StudioAiTranscriptSigner>();

        // Bedrock bridge: the Converse-API chat-client factory lives in this slice
        // (Adapters/Bedrock) so the proxy owns its own provider plumbing. TryAdd, so any other
        // feature that registers IBedrockChatClientFactory first wins and this is a no-op.
        services.TryAddSingleton<IBedrockChatClientFactory, BedrockChatClientFactory>();

        services.AddSingleton<IStudioAiProxyAdapter, AnthropicStudioAiProxyAdapter>();
        services.AddSingleton<IStudioAiProxyAdapter, OpenAiCompatibleStudioAiProxyAdapter>();
        services.AddSingleton<IStudioAiProxyAdapter, BedrockStudioAiProxyAdapter>();

        services.TryAddSingleton<StudioAiProxyService>();
        return services;
    }

    private static SocketsHttpHandler CreatePinnedDnsHandler()
        => new PinnedDnsConnector(
                static (host, cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken),
                PinnedConnectionFailures)
            .CreateHandler(maxConnectionsPerServer: int.MaxValue);
}
