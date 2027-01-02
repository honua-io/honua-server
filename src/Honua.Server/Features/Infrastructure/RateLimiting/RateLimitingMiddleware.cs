// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Diagnostics.Metrics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Core.Features.RateLimiting.Domain;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Models;
using Honua.ServiceDefaults;

namespace Honua.Infrastructure.RateLimiting;

internal sealed class RateLimitingDependencies
{
    public required IRateLimitPolicyStore PolicyStore { get; init; }
    public required IOptions<RateLimitingOptions> Options { get; init; }
    public IOptions<RateLimitThrottleOptions>? Throttles { get; init; }
    public EndpointThrottle? RequestThrottle { get; init; }
    public required ILogger<RateLimitingMiddleware> Logger { get; init; }
    public TimeProvider? TimeProvider { get; init; }
    public ShardedRateLimitCounterStore? CounterStore { get; init; }
    public PostgresRateLimitCounterStore? PostgresCounterStore { get; init; }
}

// A server-only request feature; never reconstructed from caller headers.
internal sealed class RateLimitAdmission
{
}

// General limiting meters the caller's subject counter and, for an unthrottled route, its category counter.
// Throttles meter their own endpoint counter whether or not general limiting is on.
internal sealed partial class RateLimitingMiddleware
{
    private const string TenantKeyFamily = "tenant";
    private const string UserKeyFamily = "user";
    private const string IpKeyFamily = "ip";
    private const string UnknownKeyFamily = "unknown";

    // At capacity the least-recently-used entry in the shard is evicted in O(1) so a flood of new keys
    // cannot deny unrelated subjects or stall unrelated shards.
    internal const int MaxMemoryCounterEntries = 10_000;
    private const int CounterShardCount = 16;

    internal const string RateLimitRejectedMetricName = "honua_rate_limit_rejected_total";

    private static readonly Counter<long> RateLimitRejectedCounter = HonuaTelemetry.Meter.CreateCounter<long>(
        "honua_rate_limit_rejected_total",
        unit: null,
        description: "Total requests rejected by rate limiting, tagged by key_family and policy.");
    private static long _totalRateLimitRejections;

    private static readonly RateLimitAdmission Admitted = new();
    private static readonly long MemoryCapacityLogIntervalTicks = TimeSpan.TicksPerMinute;
    private static readonly ShardedRateLimitCounterStore SharedCounterStore = new(MaxMemoryCounterEntries, CounterShardCount);

    private readonly RequestDelegate _next;
    private readonly IRateLimitPolicyStore _policyStore;
    private readonly RateLimitingOptions _options;
    private readonly RateLimitThrottleOptions _throttles;
    private readonly EndpointThrottle? _requestThrottle;
    private readonly ILogger<RateLimitingMiddleware> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ShardedRateLimitCounterStore _counterStore;
    private readonly PostgresRateLimitCounterStore? _postgresCounterStore;
    private long _lastMemoryCapacityLogTicks;

    public RateLimitingMiddleware(
        RequestDelegate next,
        RateLimitingDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _next = next;
        _policyStore = dependencies.PolicyStore;
        _options = dependencies.Options.Value;
        _throttles = dependencies.Throttles?.Value ?? new RateLimitThrottleOptions();
        _requestThrottle = dependencies.RequestThrottle;
        _logger = dependencies.Logger;
        _timeProvider = dependencies.TimeProvider ?? TimeProvider.System;
        _counterStore = dependencies.CounterStore ?? SharedCounterStore;
        _postgresCounterStore = dependencies.PostgresCounterStore;
    }

    internal static int SharedMemoryCounterCount => SharedCounterStore.Count;

    internal static long TotalRateLimitRejections => Volatile.Read(ref _totalRateLimitRejections);

    internal static void ClearSharedMemoryCounters() => SharedCounterStore.Clear();

    public async Task InvokeAsync(HttpContext context)
    {
        var throttle = ResolveThrottle(context);
        if ((!_options.Enabled && throttle is null) || ConsumeAdmittedLoopback(context))
        {
            await _next(context);
            return;
        }

        var rateLimitKey = DetermineRateLimitKey(context);
        if (string.IsNullOrEmpty(rateLimitKey))
        {
            await _next(context);
            return;
        }

        var (unavailable, rateLimitResult) = await TryCheckRateLimitAsync(context, rateLimitKey, throttle);
        if (unavailable)
        {
            return;
        }

        if (rateLimitResult is not { } result)
        {
            await _next(context);
            return;
        }

        if (result.IsAllowed)
        {
            context.Features.Set(Admitted);
            AddRateLimitHeaders(context, result);
            await _next(context);
        }
        else
        {
            await HandleRateLimitExceededAsync(context, result);
        }
    }

    private async Task<(bool Unavailable, RateLimitResult? Result)> TryCheckRateLimitAsync(
        HttpContext context,
        string rateLimitKey,
        EndpointRateLimit? throttle)
    {
        try
        {
            return (false, await CheckRateLimitAsync(rateLimitKey, context, throttle));
        }
        catch (Exception exception) when (_postgresCounterStore is not null && exception is not OperationCanceledException and not OutOfMemoryException)
        {
            var (keyFamily, keyHash) = SplitRateLimitKey(rateLimitKey);
            RateLimitingLog.RateLimitStoreUnavailableRefused(_logger, keyFamily, keyHash, exception);
            await BackpressureResponseWriter.WriteAsync(
                context,
                new BackpressureResponse
                {
                    Kind = BackpressureKind.Saturated,
                    RetryAfterSeconds = 1,
                    Detail = "Rate-limit state is temporarily unavailable. Please retry shortly."
                },
                context.RequestAborted).ConfigureAwait(false);
            return (true, null);
        }
    }

    // Only the one-use process-local attestation can install this feature.
    // The original admitted request already paid for its exact URL-import execution.
    private static bool ConsumeAdmittedLoopback(HttpContext context)
    {
        var admittedLoopback = context.Features.Get<OperationLoopbackAdmission>();
        context.Features.Set<OperationLoopbackAdmission>(null);
        return admittedLoopback is not null &&
            string.Equals(admittedLoopback.TenantId ?? string.Empty,
                context.RequestServices.GetService<ITenantContext>()?.TenantId ?? string.Empty,
                StringComparison.Ordinal);
    }

    private static string? DetermineRateLimitKey(HttpContext context)
    {
        // Skip rate limiting for health probes and metrics endpoints.
        var path = context.Request.Path;
        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/metrics", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/ready", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/healthz", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Tenant scope (resolved by TenantContextMiddleware, which runs earlier in the
        // pipeline). When present it prefixes the bucket so two tenants sharing an
        // identity provider — or an anonymous IP straddling tenants — never share a
        // counter. The id is a stable opaque tenant identifier, never a secret.
        var tenantId = ResolveTenantId(context);

        // Key on the authenticated principal first (even if RemoteIpAddress is absent, e.g. Unix
        // domain socket behind a reverse proxy). Never derive the bucket from raw, unauthenticated
        // credentials (Authorization header or ?api_key=).
        var principal = context.User;
        if (principal?.Identity?.IsAuthenticated == true)
        {
            // Prefer the stable subject identifiers carried by OIDC/JWT principals. Many
            // providers intentionally omit a display-name claim, and falling those callers
            // back to the source IP would make unrelated users behind one NAT share a bucket.
            // Try the API-key id/name fallbacks before finally using ClaimsIdentity.Name for legacy schemes.
            var authenticatedSubject = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrWhiteSpace(authenticatedSubject))
            {
                authenticatedSubject = principal.FindFirst("sub")?.Value;
            }

            if (string.IsNullOrWhiteSpace(authenticatedSubject))
            {
                authenticatedSubject = principal.FindFirst("api_key_id")?.Value;
            }

            if (string.IsNullOrWhiteSpace(authenticatedSubject))
            {
                authenticatedSubject = principal.FindFirst("api_key_name")?.Value;
            }

            if (string.IsNullOrWhiteSpace(authenticatedSubject))
            {
                authenticatedSubject = principal.Identity.Name;
            }

            if (!string.IsNullOrWhiteSpace(authenticatedSubject))
            {
                var authenticationScheme = string.IsNullOrWhiteSpace(principal.Identity.AuthenticationType)
                    ? "authenticated"
                    : principal.Identity.AuthenticationType;
                var issuer = principal.FindFirst("iss")?.Value;
                var issuerScope = string.IsNullOrWhiteSpace(issuer) ? "no-issuer" : issuer;
                // Encode every tuple component independently before adding separators. Raw
                // issuer and subject strings may themselves contain ':', so concatenating them
                // directly would let distinct validated identities collide on one counter.
                return FormatAuthenticatedSubjectKey(new AuthenticatedSubjectKeyParts
                {
                    TenantId = tenantId,
                    AuthenticationScheme = authenticationScheme,
                    IssuerScope = issuerScope,
                    AuthenticatedSubject = authenticatedSubject
                });
            }
        }

        return FormatAddressKey(tenantId, GetClientIpAddress(context));
    }

    private static string? ResolveTenantId(HttpContext context)
        => context.RequestServices?.GetService(typeof(ITenantContext)) is ITenantContext tenantContext
            && !string.IsNullOrEmpty(tenantContext.TenantId)
            ? tenantContext.TenantId
            : null;

    private static string DetermineAddressKey(HttpContext context)
        => FormatAddressKey(ResolveTenantId(context), GetClientIpAddress(context));

    // A bounded unknown bucket stands in when no client IP is available, rather than bypassing limiting.
    private static string FormatAddressKey(string? tenantId, string? clientIp)
    {
        var address = string.IsNullOrEmpty(clientIp) ? UnknownKeyFamily : clientIp;
        return string.IsNullOrEmpty(tenantId)
            ? $"{IpKeyFamily}:{address}"
            : $"{TenantKeyFamily}:{tenantId}|{IpKeyFamily}:{address}";
    }

    private async Task<RateLimitResult?> CheckRateLimitAsync(string rateLimitKey, HttpContext context, EndpointRateLimit? throttle)
    {
        try
        {
            // A request-throttle branch meters only its throttle; the main pipeline meters general limits.
            if (!_options.Enabled || _requestThrottle is not null)
            {
                return throttle is { } onlyThrottle
                    ? await CheckEndpointLimitAsync(rateLimitKey, onlyThrottle, context.RequestAborted)
                    : null;
            }

            // Always meter the subject's shared tier/global counter: the ceiling that bounds total
            // traffic for the subject across every endpoint. Tier resolution (api-key > tenant >
            // plan, else global default) feeds the same unscoped counter across tasks.
            var (subjectLimit, fromPolicyStore) = await ResolveSubjectLimitAsync(context);
            var subjectPolicy = fromPolicyStore ? RateLimitLabel.PolicyStore : RateLimitLabel.Global;
            var subjectResult = await CheckSubjectCounterAsync(rateLimitKey, subjectLimit, context.RequestAborted) with { Label = subjectPolicy };

            var endpointLimit = throttle ?? (fromPolicyStore ? null : ResolveRouteCategoryLimit(context));
            return endpointLimit is { } scopedLimit
                ? CombineResults(subjectResult, await CheckEndpointLimitAsync(rateLimitKey, scopedLimit, context.RequestAborted))
                : subjectResult;
        }
        // Process-local deployments retain their existing fail-open behavior. Shared-store
        // failures propagate to the request boundary, which refuses admission.
        catch (Exception ex) when (_postgresCounterStore is null && ex is not OperationCanceledException and not OutOfMemoryException)
        {
            var (keyFamily, keyHash) = SplitRateLimitKey(rateLimitKey);
            RateLimitingLog.RateLimitCheckFailed(_logger, keyFamily, keyHash, ex);

            return new RateLimitResult
            {
                IsAllowed = true,
                RequestsRemaining = _options.GlobalRequestsPerMinute,
                WindowReset = _timeProvider.GetUtcNow().AddMinutes(1)
            };
        }
    }

    private Task<RateLimitResult> CheckSubjectCounterAsync(string key, ResolvedRateLimit limit, CancellationToken cancellationToken)
        => _postgresCounterStore is null
            ? Task.FromResult(CheckRateLimitMemory(key.AsSpan(), limit))
            : _postgresCounterStore.AdmitAsync(key, limit, cancellationToken);

    private async Task<RateLimitResult> CheckEndpointLimitAsync(string rateLimitKey, EndpointRateLimit endpointLimit, CancellationToken cancellationToken)
    {
        var key = endpointLimit.AddressKey ?? rateLimitKey;
        var result = _postgresCounterStore is null
            ? CheckScopedRateLimitMemory(key, endpointLimit.Limit)
            : await _postgresCounterStore.AdmitAsync($"{key}|policy:{endpointLimit.Limit.Scope}", endpointLimit.Limit, cancellationToken).ConfigureAwait(false);
        return result with { Label = endpointLimit.Label };
    }

    private static RateLimitResult CombineResults(RateLimitResult subject, RateLimitResult endpoint)
    {
        if (subject.IsAllowed && endpoint.IsAllowed)
        {
            return endpoint.RequestsRemaining <= subject.RequestsRemaining ? endpoint : subject;
        }

        // At least one counter tripped. Advise the longest wait among the counters that failed.
        if (!subject.IsAllowed && !endpoint.IsAllowed)
        {
            return subject.WindowReset >= endpoint.WindowReset ? subject : endpoint;
        }

        return subject.IsAllowed ? endpoint : subject;
    }

    private RateLimitResult CheckScopedRateLimitMemory(string rateLimitKey, ResolvedRateLimit endpointLimit)
    {
        const string policySeparator = "|policy:";
        var scope = endpointLimit.Scope;
        var totalLength = rateLimitKey.Length + policySeparator.Length + scope.Length;
        char[]? rented = null;
        try
        {
            Span<char> buffer = totalLength <= 512
                ? stackalloc char[512]
                : (rented = ArrayPool<char>.Shared.Rent(totalLength));

            rateLimitKey.AsSpan().CopyTo(buffer);
            policySeparator.AsSpan().CopyTo(buffer[rateLimitKey.Length..]);
            scope.AsSpan().CopyTo(buffer[(rateLimitKey.Length + policySeparator.Length)..]);

            return CheckRateLimitMemory(buffer[..totalLength], endpointLimit);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private RateLimitResult CheckRateLimitMemory(ReadOnlySpan<char> counterKey, ResolvedRateLimit resolved)
    {
        var now = _timeProvider.GetUtcNow();
        var outcome = _counterStore.RecordHit(counterKey, resolved, now);
        if (outcome.Evicted)
        {
            LogMemoryCounterEviction(now);
        }

        return outcome.Result;
    }

    private void LogMemoryCounterEviction(DateTimeOffset now)
    {
        var lastTicks = Volatile.Read(ref _lastMemoryCapacityLogTicks);
        if (now.UtcTicks - lastTicks < MemoryCapacityLogIntervalTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastMemoryCapacityLogTicks, now.UtcTicks, lastTicks) == lastTicks)
        {
            RateLimitingLog.MemoryCounterCapacityEvicted(_logger, _counterStore.Capacity);
        }
    }

    private async Task<(ResolvedRateLimit Limit, bool FromPolicyStore)> ResolveSubjectLimitAsync(HttpContext context)
    {
        // Subject-tier policies (per-plan / per-tenant / per-api-key) drive the ceiling when one
        // matches. Resolution order is centralized in RateLimitPolicyResolver so the precedence is
        // identical everywhere it is applied. Tier limits meter the subject across all endpoints, so
        // they carry no endpoint scope.
        IReadOnlyList<RateLimitPolicy>? policies;
        try
        {
            policies = await _policyStore.ListPoliciesAsync(context.RequestAborted);
        }
        // A process-local policy store falls back to the global default on failure.
        catch (Exception ex) when (_postgresCounterStore is null && ex is not OperationCanceledException and not OutOfMemoryException)
        {
            RateLimitingLog.PolicyStoreUnavailable(_logger, ex);
            policies = null;
        }
        // Retrying cannot make a policy readable, and refusing every request would also refuse the one that deletes it.
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            RateLimitingLog.PolicyStoreUnavailable(_logger, ex);
            policies = null;
        }

        if (policies is { Count: > 0 })
        {
            var descriptor = BuildRequestDescriptor(context);
            var policy = RateLimitPolicyResolver.Resolve(policies, descriptor);
            if (policy is not null && policy.RequestsPerWindow > 0 && policy.WindowDuration > TimeSpan.Zero)
            {
                return (new ResolvedRateLimit(policy.RequestsPerWindow, policy.WindowDuration, string.Empty), true);
            }
        }

        // Global default (one-minute window), shared across endpoints for the subject.
        return (new ResolvedRateLimit(_options.GlobalRequestsPerMinute, TimeSpan.FromMinutes(1), string.Empty), false);
    }

    private static void AddRateLimitHeaders(HttpContext context, RateLimitResult result)
    {
        context.Response.Headers.TryAdd("X-RateLimit-Limit", result.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        context.Response.Headers.TryAdd("X-RateLimit-Remaining", result.RequestsRemaining.ToString(System.Globalization.CultureInfo.InvariantCulture));
        context.Response.Headers.TryAdd("X-RateLimit-Reset", result.WindowReset.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task HandleRateLimitExceededAsync(HttpContext context, RateLimitResult result)
    {
        var (keyFamily, keyHash) = SplitRateLimitKey(DetermineRateLimitKey(context));
        RateLimitingLog.RateLimitExceeded(_logger, keyFamily, keyHash, result.RequestCount, result.Limit);
        RecordRateLimitRejection(keyFamily, result.Label.Policy);

        AddRateLimitHeaders(context, result);

        // RFC 9110 Retry-After: advise clients how long to wait (in whole seconds, never
        // negative) before retrying. Mirrors the X-RateLimit-Reset window boundary.
        var retryAfterSeconds = Math.Max(0, (int)Math.Ceiling((result.WindowReset - _timeProvider.GetUtcNow()).TotalSeconds));
        var rejection = new BackpressureResponse
        {
            Kind = BackpressureKind.Throttled,
            RetryAfterSeconds = retryAfterSeconds,
            Detail = result.Label.DescribeRejection(retryAfterSeconds),
        };
        await BackpressureResponseWriter.WriteAsync(context, rejection, context.RequestAborted).ConfigureAwait(false);
    }

    private static void RecordRateLimitRejection(string keyFamily, string policy)
    {
        Interlocked.Increment(ref _totalRateLimitRejections);
        RateLimitRejectedCounter.Add(
            1,
            new KeyValuePair<string, object?>("key_family", keyFamily),
            new KeyValuePair<string, object?>("policy", policy));
    }

    private static string? GetClientIpAddress(HttpContext context)
    {
        // Trust the connection IP only. If forwarded headers are enabled, the
        // ASP.NET Core forwarded-headers middleware will already have rewritten
        // RemoteIpAddress after validating the proxy against the known-proxy list.
        // Anonymous keys use this string; authenticated keys use the subject and never this value.
        return ClientAddressPartition.From(context.Connection.RemoteIpAddress);
    }
}

internal readonly record struct ResolvedRateLimit(int Limit, TimeSpan Window, string Scope);

internal readonly record struct EndpointRateLimit(ResolvedRateLimit Limit, RateLimitLabel Label, string? AddressKey = null);

internal readonly record struct RateLimitResult
{
    public required bool IsAllowed { get; init; }

    public required int RequestsRemaining { get; init; }

    public required DateTimeOffset WindowReset { get; init; }

    public int RequestCount { get; init; }

    public int Limit { get; init; }

    public RateLimitLabel Label { get; init; }
}
