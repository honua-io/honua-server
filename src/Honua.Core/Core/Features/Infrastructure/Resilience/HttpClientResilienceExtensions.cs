// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using System.Diagnostics.CodeAnalysis;

namespace Honua.Core.Features.Infrastructure.Resilience;

public static partial class HttpClientResilienceExtensions
{
    public static IHttpClientBuilder AddResilientHttpClient<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TClient>(
        this IServiceCollection services,
        string serviceType,
        ResiliencePolicyOptions? options = null,
        Action<HttpClient>? configureClient = null,
        Func<HttpMessageHandler>? configureHandler = null)
        where TClient : class
    {
        var builder = services.AddHttpClient<TClient>();

        if (configureClient is not null)
        {
            builder.ConfigureHttpClient(configureClient);
        }

        if (configureHandler is not null)
        {
            builder.ConfigurePrimaryHttpMessageHandler(configureHandler);
        }

        return builder.AddHttpResiliencePolicy(serviceType, options);
    }

    public static IHttpClientBuilder AddResilientHttpClient(
        this IServiceCollection services,
        string name,
        string serviceType,
        ResiliencePolicyOptions? options = null,
        Action<HttpClient>? configureClient = null,
        Func<HttpMessageHandler>? configureHandler = null)
    {
        var builder = services.AddHttpClient(name);

        if (configureClient is not null)
        {
            builder.ConfigureHttpClient(configureClient);
        }

        if (configureHandler is not null)
        {
            builder.ConfigurePrimaryHttpMessageHandler(configureHandler);
        }

        return builder.AddHttpResiliencePolicy(serviceType, options);
    }

    public static IHttpClientBuilder AddHttpResiliencePolicy(
        this IHttpClientBuilder builder,
        string serviceType,
        ResiliencePolicyOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceType);

        return builder.AddPolicyHandler((serviceProvider, request) =>
        {
            var logger = serviceProvider.GetService<ILogger<HttpResilienceHandler>>();
            var meter = serviceProvider.GetService<object>(); // Placeholder for metrics

            var policy = HttpResiliencePolicies.GetHttpPolicy(serviceType, request.RequestUri, options);
            var context = CreateResilienceContext(new ResilienceContextTarget(request.RequestUri, serviceType)
            {
                Logger = logger,
                Meter = meter,
            });
            AttachPolicyExecutionContext(request, context);
            return policy;
        });
    }

    private readonly record struct ResilienceContextTarget(Uri? RequestUri, string ServiceType)
    {
        public ILogger? Logger { get; init; }
        public object? Meter { get; init; }
    }

    private static Context CreateResilienceContext(ResilienceContextTarget target)
    {
        return HttpResiliencePolicies.CreateHttpContext(
            onRetry: (result, delay, attempt) =>
            {
                var errorMessage = GetFailureMessage(result);
                if (target.Logger is not null)
                {
                    LogRetry(target.Logger, DescribeEndpoint(target.RequestUri), attempt, delay.TotalMilliseconds, target.ServiceType, errorMessage);
                }

                RecordRetryMetrics(target.Meter, target.ServiceType, attempt, delay);
            },
            onCircuitBreaker: (result, state, duration) =>
            {
                if (target.Logger is not null)
                {
                    LogCircuitStateChange(target.Logger, target.ServiceType, new CircuitStateTransition(state, duration, result));
                }

                RecordCircuitBreakerMetrics(target.Meter, target.ServiceType, state);
            });
    }

    private readonly record struct CircuitStateTransition(
        CircuitState State,
        TimeSpan Duration,
        DelegateResult<HttpResponseMessage> Result);

    private static void LogCircuitStateChange(
        ILogger logger,
        string serviceType,
        CircuitStateTransition transition)
    {
        switch (transition.State)
        {
            case CircuitState.Open:
                LogCircuitOpened(logger, serviceType, transition.Duration.TotalMilliseconds, GetFailureMessage(transition.Result));
                break;
            case CircuitState.HalfOpen:
                LogCircuitHalfOpen(logger, serviceType);
                break;
            case CircuitState.Closed:
                LogCircuitClosed(logger, serviceType);
                break;
        }
    }

    // PolicyHttpMessageHandler captures the request's context before it selects the policy,
    // so the callbacks are merged into that context rather than replacing it; otherwise the
    // retry/circuit-breaker callbacks above are never invoked and resilience events go unlogged.
    private static void AttachPolicyExecutionContext(HttpRequestMessage request, Context context)
    {
        if (request.GetPolicyExecutionContext() is { } requestContext)
        {
            foreach (var (key, value) in context)
            {
                requestContext[key] = value;
            }
        }
        else
        {
            request.SetPolicyExecutionContext(context);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "HTTP request to {Endpoint} failed (attempt {Attempt}), retrying in {DelayMs}ms. Service: {ServiceType}, Error: {ErrorMessage}")]
    private static partial void LogRetry(
        ILogger logger,
        string endpoint,
        int attempt,
        double delayMs,
        string serviceType,
        string errorMessage);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Circuit breaker opened for service {ServiceType} for {DurationMs}ms. Last error: {ErrorMessage}")]
    private static partial void LogCircuitOpened(
        ILogger logger,
        string serviceType,
        double durationMs,
        string errorMessage);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Circuit breaker for service {ServiceType} is half-open, allowing test request")]
    private static partial void LogCircuitHalfOpen(
        ILogger logger,
        string serviceType);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Circuit breaker for service {ServiceType} closed successfully")]
    private static partial void LogCircuitClosed(
        ILogger logger,
        string serviceType);

    // Paths, queries and user info can carry credentials (webhook secrets, signed URLs), so only the server is named.
    internal static string DescribeEndpoint(Uri? requestUri)
        => requestUri is { IsAbsoluteUri: true }
            ? requestUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : "unknown endpoint";

    internal static string GetFailureMessage(DelegateResult<HttpResponseMessage> result)
    {
        if (result.Exception is not null)
        {
            return DiagnosticTextRedactor.ScrubText(result.Exception.Message);
        }

        if (result.Result is not null)
        {
            return $"HTTP {(int)result.Result.StatusCode} {result.Result.StatusCode}";
        }

        return "Unknown failure";
    }

    private static void RecordRetryMetrics(object? meter, string serviceType, int attempt, TimeSpan delay)
    {
        // Metrics recording is optional - if System.Diagnostics.DiagnosticSource is available,
        // this could be enhanced to emit telemetry. For now, we'll skip metrics to avoid
        // adding dependencies to Core.
    }

    private static void RecordCircuitBreakerMetrics(object? meter, string serviceType, CircuitState state)
    {
        // Metrics recording is optional - if System.Diagnostics.DiagnosticSource is available,
        // this could be enhanced to emit telemetry. For now, we'll skip metrics to avoid
        // adding dependencies to Core.
    }
}

internal sealed class HttpResilienceHandler
{
    // This class exists solely to provide a logger category for HTTP resilience operations
}
