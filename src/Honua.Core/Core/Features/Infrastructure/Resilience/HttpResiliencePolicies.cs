// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using Polly;
using Polly.CircuitBreaker;
using Polly.Wrap;

namespace Honua.Core.Features.Infrastructure.Resilience;

public static class HttpResiliencePolicies
{
    internal const string OnRetryCallbackKey = "OnRetryCallback";

    internal const string OnCircuitBreakerCallbackKey = "OnCircuitBreakerCallback";

    internal const int MaxCachedPolicies = 1024;

    private static readonly Lock PolicyCacheLock = new();

    private static readonly Dictionary<PolicyCacheKey, LinkedListNode<PolicyCacheEntry>> PolicyCache = new();

    private static readonly LinkedList<PolicyCacheEntry> PolicyCacheLru = new();

    public static ResiliencePolicyOptions HttpDefaults { get; } = new()
    {
        MaxRetryAttempts = 3,
        BaseDelay = TimeSpan.FromMilliseconds(500),
        BackoffExponent = 2.0,
        JitterPercentage = 0.2,
        CircuitBreakerFailures = 5,
        CircuitBreakDuration = TimeSpan.FromSeconds(30)
    };

    public static ResiliencePolicyOptions FastApiDefaults { get; } = new()
    {
        MaxRetryAttempts = 2,
        BaseDelay = TimeSpan.FromMilliseconds(200),
        BackoffExponent = 1.5,
        JitterPercentage = 0.15,
        CircuitBreakerFailures = 3,
        CircuitBreakDuration = TimeSpan.FromSeconds(15)
    };

    public static ResiliencePolicyOptions SlowServiceDefaults { get; } = new()
    {
        MaxRetryAttempts = 5,
        BaseDelay = TimeSpan.FromSeconds(1),
        BackoffExponent = 2.0,
        JitterPercentage = 0.25,
        CircuitBreakerFailures = 8,
        CircuitBreakDuration = TimeSpan.FromMinutes(2)
    };

    public static IAsyncPolicy<HttpResponseMessage> GetHttpPolicy(
        string serviceType,
        ResiliencePolicyOptions? options = null)
        => GetHttpPolicy(serviceType, requestUri: null, options);

    internal static IAsyncPolicy<HttpResponseMessage> GetHttpPolicy(
        string serviceType,
        Uri? requestUri,
        ResiliencePolicyOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceType);
        var effectiveOptions = options ?? HttpDefaults;
        var authorityScope = GetAuthorityScope(requestUri);
        var cacheKey = PolicyCacheKey.Create(serviceType, authorityScope, effectiveOptions);

        return GetOrAddPolicy(cacheKey, effectiveOptions);
    }

    public static Context CreateHttpContext(
        Action<DelegateResult<HttpResponseMessage>, TimeSpan, int>? onRetry = null,
        Action<DelegateResult<HttpResponseMessage>, CircuitState, TimeSpan>? onCircuitBreaker = null)
    {
        var context = new Context();

        if (onRetry is not null)
        {
            context[OnRetryCallbackKey] = onRetry;
        }

        if (onCircuitBreaker is not null)
        {
            context[OnCircuitBreakerCallbackKey] = onCircuitBreaker;
        }

        return context;
    }

    public static bool IsTransientHttpFailure(DelegateResult<HttpResponseMessage> result)
    {
        // Handle exceptions
        if (result.Exception is not null)
        {
            return result.Exception switch
            {
                HttpRequestException => true,
                TaskCanceledException tcx when tcx.InnerException is TimeoutException => true,
                SocketException => true,
                _ => false
            };
        }

        // Handle HTTP response status codes
        if (result.Result is not null)
        {
            return result.Result.StatusCode switch
            {
                HttpStatusCode.InternalServerError => true,      // 500
                HttpStatusCode.BadGateway => true,               // 502
                HttpStatusCode.ServiceUnavailable => true,      // 503
                HttpStatusCode.GatewayTimeout => true,          // 504
                HttpStatusCode.RequestTimeout => true,          // 408
                HttpStatusCode.TooManyRequests => true,         // 429
                _ => false
            };
        }

        return false;
    }

    internal static IAsyncPolicy<HttpResponseMessage> CreateFreshHttpPolicy(ResiliencePolicyOptions? options = null)
        => BuildHttpPolicy(options ?? HttpDefaults);

    internal static int CachedPolicyCount
    {
        get
        {
            lock (PolicyCacheLock)
            {
                return PolicyCache.Count;
            }
        }
    }

    private static IAsyncPolicy<HttpResponseMessage> GetOrAddPolicy(
        PolicyCacheKey cacheKey,
        ResiliencePolicyOptions options)
    {
        lock (PolicyCacheLock)
        {
            if (PolicyCache.TryGetValue(cacheKey, out var existingNode))
            {
                PolicyCacheLru.Remove(existingNode);
                PolicyCacheLru.AddFirst(existingNode);
                return existingNode.Value.Policy;
            }

            if (PolicyCache.Count >= MaxCachedPolicies && PolicyCacheLru.Last is { } evictedNode)
            {
                PolicyCacheLru.RemoveLast();
                PolicyCache.Remove(evictedNode.Value.Key);
            }

            var policy = BuildHttpPolicy(options);
            var node = PolicyCacheLru.AddFirst(new PolicyCacheEntry(cacheKey, policy));
            PolicyCache[cacheKey] = node;
            return policy;
        }
    }

    private static string GetAuthorityScope(Uri? requestUri)
        => requestUri is { IsAbsoluteUri: true }
            ? requestUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped).ToLowerInvariant()
            : string.Empty;

    private static AsyncPolicyWrap<HttpResponseMessage> BuildHttpPolicy(ResiliencePolicyOptions options)
    {
        var builder = Policy<HttpResponseMessage>
            .HandleResult(response => IsTransientHttpFailure(new DelegateResult<HttpResponseMessage>(response)))
            .Or<HttpRequestException>()
            .Or<TaskCanceledException>(tcx => tcx.InnerException is TimeoutException)
            .Or<SocketException>();

        var retryPolicy = builder.WaitAndRetryAsync(
            options.MaxRetryAttempts,
            attempt => options.GetDelay(attempt),
            (result, delay, attempt, context) =>
            {
                try
                {
                    if (context.TryGetValue(OnRetryCallbackKey, out var obj) &&
                        obj is Action<DelegateResult<HttpResponseMessage>, TimeSpan, int> callback)
                    {
                        callback(result, delay, attempt);
                    }
                }
                finally
                {
                    result.Result?.Dispose();
                }
            });

        var circuitPolicy = builder.CircuitBreakerAsync(
            options.CircuitBreakerFailures,
            options.CircuitBreakDuration,
            onBreak: (result, breakDelay, context) =>
            {
                if (context.TryGetValue(OnCircuitBreakerCallbackKey, out var obj) &&
                    obj is Action<DelegateResult<HttpResponseMessage>, CircuitState, TimeSpan> callback)
                {
                    callback(result, CircuitState.Open, breakDelay);
                }
            },
            onReset: _ =>
            {
                // Reset events are not currently observed by tests.
            },
            onHalfOpen: () =>
            {
                // Half-open events are not currently observed by tests.
            });

        // Wrap the circuit breaker outside the retry policy so retries within a single request
        // count as one logical request failure rather than tripping the breaker on one call.
        return Policy.WrapAsync(circuitPolicy, retryPolicy);
    }

    private readonly record struct PolicyCacheEntry(PolicyCacheKey Key, IAsyncPolicy<HttpResponseMessage> Policy);

    private readonly record struct PolicyCacheKey(
        string ServiceType,
        string AuthorityScope,
        ResiliencePolicyOptions Options)
    {
        public static PolicyCacheKey Create(
            string serviceType,
            string authorityScope,
            ResiliencePolicyOptions options)
            => new(serviceType, authorityScope, options with { });
    }
}
