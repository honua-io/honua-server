// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure;

[Collection("Database")]
public class HttpResiliencePolicyTests
{
    private readonly ITestOutputHelper _output;

    public HttpResiliencePolicyTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task HttpPolicy_WithTransientFailures_RetriesCorrectly()
    {
        // Arrange
        var retryCount = 0;
        var expectedRetries = 3;
        var policy = HttpResiliencePolicies.CreateFreshHttpPolicy(new ResiliencePolicyOptions
        {
            MaxRetryAttempts = expectedRetries,
            BaseDelay = TimeSpan.FromMilliseconds(10)
        });

        var context = HttpResiliencePolicies.CreateHttpContext(
            onRetry: (result, delay, attempt) =>
            {
                retryCount++;
                _output.WriteLine($"Retry {attempt}, Delay: {delay.TotalMilliseconds}ms");
            });

        // Act & Assert
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            policy.ExecuteAsync(async _ =>
            {
                await Task.Delay(1);
                throw new HttpRequestException("Simulated failure");
            }, context));

        // Verify retries occurred
        Assert.Equal(expectedRetries, retryCount);
    }

    [Fact]
    public async Task HttpPolicy_WithServerError_RetriesCorrectly()
    {
        // Arrange
        var retryCount = 0;
        var policy = HttpResiliencePolicies.CreateFreshHttpPolicy(new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(10)
        });

        var context = HttpResiliencePolicies.CreateHttpContext(
            onRetry: (result, delay, attempt) => retryCount++);

        // Act & Assert
        var result = await policy.ExecuteAsync(async _ =>
        {
            await Task.Delay(1);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }, context);

        // Verify retries occurred
        Assert.Equal(2, retryCount);
        Assert.Equal(HttpStatusCode.InternalServerError, result.StatusCode);
        result.Dispose();
    }

    [Fact]
    public async Task HttpPolicy_WithSuccessfulResponse_DoesNotRetry()
    {
        // Arrange
        var retryCount = 0;
        var policy = HttpResiliencePolicies.CreateFreshHttpPolicy();

        var context = HttpResiliencePolicies.CreateHttpContext(
            onRetry: (result, delay, attempt) => retryCount++);

        // Act
        var result = await policy.ExecuteAsync(async _ =>
        {
            await Task.Delay(1);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }, context);

        // Assert
        Assert.Equal(0, retryCount);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        result.Dispose();
    }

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

    [Fact]
    public void IsTransientHttpFailure_WithTransientErrors_ReturnsTrue()
    {
        // Arrange & Act & Assert
        var httpException = new DelegateResult<HttpResponseMessage>(new HttpRequestException("Network error"));
        Assert.True(HttpResiliencePolicies.IsTransientHttpFailure(httpException));

        var timeoutException = new DelegateResult<HttpResponseMessage>(
            new TaskCanceledException("Timeout", new TimeoutException()));
        Assert.True(HttpResiliencePolicies.IsTransientHttpFailure(timeoutException));

        using var serverErrorResponse = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var serverError = new DelegateResult<HttpResponseMessage>(serverErrorResponse);
        Assert.True(HttpResiliencePolicies.IsTransientHttpFailure(serverError));

        using var serviceUnavailableResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var serviceUnavailable = new DelegateResult<HttpResponseMessage>(serviceUnavailableResponse);
        Assert.True(HttpResiliencePolicies.IsTransientHttpFailure(serviceUnavailable));

        using var tooManyRequestsResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        var tooManyRequests = new DelegateResult<HttpResponseMessage>(tooManyRequestsResponse);
        Assert.True(HttpResiliencePolicies.IsTransientHttpFailure(tooManyRequests));
    }

    [Fact]
    public void IsTransientHttpFailure_WithNonTransientErrors_ReturnsFalse()
    {
        // Arrange & Act & Assert
        using var notFoundResponse = new HttpResponseMessage(HttpStatusCode.NotFound);
        var notFound = new DelegateResult<HttpResponseMessage>(notFoundResponse);
        Assert.False(HttpResiliencePolicies.IsTransientHttpFailure(notFound));

        using var badRequestResponse = new HttpResponseMessage(HttpStatusCode.BadRequest);
        var badRequest = new DelegateResult<HttpResponseMessage>(badRequestResponse);
        Assert.False(HttpResiliencePolicies.IsTransientHttpFailure(badRequest));

        using var unauthorizedResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var unauthorized = new DelegateResult<HttpResponseMessage>(unauthorizedResponse);
        Assert.False(HttpResiliencePolicies.IsTransientHttpFailure(unauthorized));

        var argumentException = new DelegateResult<HttpResponseMessage>(
            new ArgumentException("Invalid argument"));
        Assert.False(HttpResiliencePolicies.IsTransientHttpFailure(argumentException));
    }

    [Fact]
    public void HttpResiliencePolicies_DefaultConfigurations_AreValid()
    {
        // Arrange & Act
        var httpDefaults = HttpResiliencePolicies.HttpDefaults;
        var fastApiDefaults = HttpResiliencePolicies.FastApiDefaults;
        var slowServiceDefaults = HttpResiliencePolicies.SlowServiceDefaults;

        // Assert - Verify configurations make sense
        Assert.True(httpDefaults.MaxRetryAttempts >= 0);
        Assert.True(httpDefaults.BaseDelay.TotalMilliseconds > 0);
        Assert.True(httpDefaults.CircuitBreakerFailures > 0);
        Assert.True(httpDefaults.CircuitBreakDuration.TotalSeconds > 0);

        Assert.True(fastApiDefaults.MaxRetryAttempts <= httpDefaults.MaxRetryAttempts);
        Assert.True(fastApiDefaults.BaseDelay <= httpDefaults.BaseDelay);
        Assert.True(fastApiDefaults.CircuitBreakDuration <= httpDefaults.CircuitBreakDuration);

        Assert.True(slowServiceDefaults.MaxRetryAttempts >= httpDefaults.MaxRetryAttempts);
        Assert.True(slowServiceDefaults.BaseDelay >= httpDefaults.BaseDelay);
        Assert.True(slowServiceDefaults.CircuitBreakDuration >= httpDefaults.CircuitBreakDuration);
    }

    [Fact]
    public void HttpClientResilienceExtensions_ServiceRegistration_WorksCorrectly()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddConsole());

        // Act
        services.AddResilientHttpClient<TestHttpClient>(
            "test-service",
            HttpResiliencePolicies.FastApiDefaults);

        var serviceProvider = services.BuildServiceProvider();

        // Assert
        var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
        var httpClient = httpClientFactory.CreateClient(typeof(TestHttpClient).FullName!);

        Assert.NotNull(httpClient);
        Assert.True(httpClient.Timeout > TimeSpan.Zero);
    }

    [Fact]
    public void HttpClientResilienceExtensions_NamedClientRegistration_WorksCorrectly()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddConsole());

        // Act
        services.AddResilientHttpClient(
            "test-client",
            "test-service",
            HttpResiliencePolicies.HttpDefaults);

        var serviceProvider = services.BuildServiceProvider();

        // Assert
        var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
        var httpClient = httpClientFactory.CreateClient("test-client");

        Assert.NotNull(httpClient);
    }

    [UnitTheory]
    [InlineData("https://user:word@hooks.example.com/services/path?sig=query", "https://hooks.example.com")]
    [InlineData("http://storage.example.com:8081/bucket/key?signature=value", "http://storage.example.com:8081")]
    public void DescribeEndpoint_NamesOnlyTheServer(string requestUri, string expected)
        => Assert.Equal(expected, HttpClientResilienceExtensions.DescribeEndpoint(new Uri(requestUri)));

    [Fact]
    public async Task CircuitBreaker_WithConsecutiveFailures_OpensCircuit()
    {
        // Arrange
        var failureCount = 0;
        var circuitOpened = false;
        var policy = HttpResiliencePolicies.CreateFreshHttpPolicy(new ResiliencePolicyOptions
        {
            MaxRetryAttempts = 0, // No retries to test circuit breaker directly
            CircuitBreakerFailures = 3,
            CircuitBreakDuration = TimeSpan.FromMilliseconds(100)
        });

        var context = HttpResiliencePolicies.CreateHttpContext(
            onCircuitBreaker: (result, state, duration) =>
            {
                if (state == CircuitState.Open)
                {
                    circuitOpened = true;
                    _output.WriteLine($"Circuit breaker opened for {duration.TotalMilliseconds}ms");
                }
            });

        // Act - Cause failures to open circuit breaker
        for (int i = 0; i < 5; i++)
        {
            try
            {
                await policy.ExecuteAsync(async _ =>
                {
                    await Task.Delay(1);
                    failureCount++;
                    throw new HttpRequestException($"Failure {failureCount}");
                }, context);
            }
            catch (HttpRequestException)
            {
                // Expected failures
            }
            catch (BrokenCircuitException)
            {
                // Circuit breaker opened - this is what we want to test
                _output.WriteLine($"Circuit breaker blocked request after {failureCount} failures");
                break;
            }
        }

        // Assert
        Assert.True(circuitOpened, "Circuit breaker should have opened");
        Assert.True(failureCount >= 3, $"Should have at least 3 failures, got {failureCount}");
    }

    private sealed class TestHttpClient
    {
        public TestHttpClient(HttpClient httpClient)
        {
            HttpClient = httpClient;
        }

        public HttpClient HttpClient { get; }
    }
}
