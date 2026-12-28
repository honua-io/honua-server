// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using Honua.Core.Features.Infrastructure.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Polly.CircuitBreaker;

namespace Honua.Core.Tests.Features.Infrastructure.Resilience;

public sealed class HttpResiliencePoliciesTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void GetHttpPolicy_WithEquivalentOptions_ReusesCachedPolicy()
    {
        // Arrange
        var serviceType = $"test-service-{Guid.NewGuid():N}";
        var firstOptions = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(25),
            BackoffExponent = 1.5,
            JitterPercentage = 0.1,
            CircuitBreakerFailures = 4,
            CircuitBreakDuration = TimeSpan.FromSeconds(5)
        };
        var secondOptions = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(25),
            BackoffExponent = 1.5,
            JitterPercentage = 0.1,
            CircuitBreakerFailures = 4,
            CircuitBreakDuration = TimeSpan.FromSeconds(5)
        };

        // Act
        var first = HttpResiliencePolicies.GetHttpPolicy(serviceType, firstOptions);
        var second = HttpResiliencePolicies.GetHttpPolicy(serviceType, secondOptions);

        // Assert
        Assert.Same(first, second);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetDelay_WithOverflowingExponentOrBaseDelay_ClampsInsteadOfThrowing()
    {
        var overflowing = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 3,
            BaseDelay = TimeSpan.FromSeconds(1),
            BackoffExponent = 2.0,
            JitterPercentage = 0.0
        };
        var delay = overflowing.GetDelay(2000);
        Assert.True(delay > TimeSpan.Zero && delay <= TimeSpan.FromDays(1));

        var infinite = new ResiliencePolicyOptions
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            BackoffExponent = double.PositiveInfinity,
            JitterPercentage = 0.0
        };
        Assert.Equal(TimeSpan.FromDays(1), infinite.GetDelay(1));

        var nan = new ResiliencePolicyOptions
        {
            BaseDelay = TimeSpan.FromSeconds(1),
            BackoffExponent = double.NaN,
            JitterPercentage = 0.0
        };
        Assert.Equal(TimeSpan.Zero, nan.GetDelay(1));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CreateFreshHttpPolicy_OnRetry_DisposesRetriedResponsesAndKeepsFinalResponseAlive()
    {
        var created = new List<HttpResponseMessage>();
        var policy = HttpResiliencePolicies.CreateFreshHttpPolicy(new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(1),
            BackoffExponent = 1.0,
            JitterPercentage = 0.0,
            CircuitBreakerFailures = 5,
            CircuitBreakDuration = TimeSpan.FromSeconds(5)
        });

        using var finalResponse = await policy.ExecuteAsync(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("retry"),
            };
            created.Add(response);
            return Task.FromResult(response);
        });

        Assert.Equal(3, created.Count);
        Assert.Throws<ObjectDisposedException>(() => created[0].Content.ReadAsStream());
        Assert.Throws<ObjectDisposedException>(() => created[1].Content.ReadAsStream());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, created[2].StatusCode);
        Assert.Same(created[2], finalResponse);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task CreateFreshHttpPolicy_SingleFailingRequestWithRetries_DoesNotOpenCircuitBreaker()
    {
        var policy = HttpResiliencePolicies.CreateFreshHttpPolicy(new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(1),
            BackoffExponent = 1.0,
            JitterPercentage = 0.0,
            CircuitBreakerFailures = 3,
            CircuitBreakDuration = TimeSpan.FromSeconds(30)
        });

        // One failing request exhausts 3 total attempts (initial + 2 retries), which must count as 1 breaker failure.
        using (var failed = await policy.ExecuteAsync(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        // Next request succeeds because the circuit breaker is still closed.
        using (var recovered = await policy.ExecuteAsync(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))
        {
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        }

        // Three consecutive failing requests open the breaker.
        for (var i = 0; i < 3; i++)
        {
            using var response = await policy.ExecuteAsync(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }

        await Assert.ThrowsAnyAsync<BrokenCircuitException>(() =>
            policy.ExecuteAsync(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AddHttpResiliencePolicy_IsolatesCircuitBreakersPerTargetAuthority()
    {
        var serviceType = $"webhooks-{Guid.NewGuid():N}";
        var client = BuildTenantWebhookClient(serviceType);

        for (var i = 0; i < 2; i++)
        {
            using var failed = await client.GetAsync("https://broken-tenant.example.com/hook");
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }

        await Assert.ThrowsAnyAsync<BrokenCircuitException>(() =>
            client.GetAsync("https://broken-tenant.example.com/other-path"));

        using var healthy = await client.GetAsync("https://healthy-tenant.example.com/hook");
        Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
    }

    private static HttpClient BuildTenantWebhookClient(string serviceType)
    {
        var options = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 1,
            BaseDelay = TimeSpan.FromMilliseconds(1),
            BackoffExponent = 1.0,
            JitterPercentage = 0.0,
            CircuitBreakerFailures = 2,
            CircuitBreakDuration = TimeSpan.FromSeconds(30)
        };

        var services = new ServiceCollection();
        services.AddResilientHttpClient(
            "tenant-webhooks",
            serviceType,
            options,
            configureHandler: () => new DelegateHttpMessageHandler(request =>
                Task.FromResult(new HttpResponseMessage(
                    request.RequestUri?.Host == "broken-tenant.example.com"
                        ? HttpStatusCode.InternalServerError
                        : HttpStatusCode.OK))));
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("tenant-webhooks");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task AddHttpResiliencePolicy_RedactsSecretsFromLoggedExceptionMessages()
    {
        var messages = new ConcurrentQueue<string>();
        var client = BuildSecretRedactingClient($"redaction-{Guid.NewGuid():N}", messages);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("https://hooks.example.com/hook?sig=should-not-log"));

        Assert.NotEmpty(messages);
        Assert.Contains(messages, message => message.Contains("[REDACTED]", StringComparison.Ordinal));
        foreach (var message in messages)
        {
            Assert.DoesNotContain("topsecret", message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-query-token", message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-bearer-123", message, StringComparison.Ordinal);
            Assert.DoesNotContain("should-not-log", message, StringComparison.Ordinal);
        }
    }

    private static HttpClient BuildSecretRedactingClient(string serviceType, ConcurrentQueue<string> messages)
    {
        var logger = Substitute.For<ILogger<HttpResilienceHandler>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
#pragma warning disable CA1873 // NSubstitute matcher expressions do not evaluate logging arguments at runtime.
        logger.When(x => x.Log(
                Arg.Any<LogLevel>(),
                Arg.Any<EventId>(),
                Arg.Any<Arg.AnyType>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<Arg.AnyType, Exception?, string>>()))
#pragma warning restore CA1873
            .Do(call =>
            {
                var formatter = (Delegate)call.Args()[4];
                messages.Enqueue((string)formatter.DynamicInvoke(call.Args()[2], call.Args()[3])!);
            });
        var options = new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 1,
            BaseDelay = TimeSpan.FromMilliseconds(1),
            BackoffExponent = 1.0,
            JitterPercentage = 0.0,
            CircuitBreakerFailures = 1,
            CircuitBreakDuration = TimeSpan.FromSeconds(30)
        };

        var services = new ServiceCollection();
        services.AddSingleton(logger);
        services.AddResilientHttpClient(
            "secret-redaction-client",
            serviceType,
            options,
            configureHandler: () => new DelegateHttpMessageHandler(_ =>
                throw new HttpRequestException(
                    "Upstream error at https://user:topsecret@hooks.example.com/hook?token=secret-query-token with Authorization: Bearer secret-bearer-123")));
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("secret-redaction-client");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetHttpPolicy_BoundedCache_NeverExceedsMaxCachedPolicies()
    {
        var serviceType = $"bounded-{Guid.NewGuid():N}";
        var total = HttpResiliencePolicies.MaxCachedPolicies + 32;

        for (var i = 0; i < total; i++)
        {
            _ = HttpResiliencePolicies.GetHttpPolicy(
                serviceType,
                new Uri($"https://host-{i}.example.com/hook"),
                HttpResiliencePolicies.FastApiDefaults);
        }

        Assert.True(HttpResiliencePolicies.CachedPolicyCount <= HttpResiliencePolicies.MaxCachedPolicies);
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
