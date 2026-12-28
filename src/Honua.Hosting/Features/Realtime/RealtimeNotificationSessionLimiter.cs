// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Realtime;

internal readonly record struct RealtimeNotificationSessionLimits(
    int MaxPerPrincipal,
    int MaxPerTenant,
    int MaxPerNode);

internal enum RealtimeNotificationAdmissionLimit
{
    None,
    Principal,
    Tenant,
    Node,
}

// Bounds concurrent SSE and WebSocket notification streams per principal (or anonymous IP), tenant, and node.
internal sealed class RealtimeNotificationSessionLimiter(RealtimeNotificationSessionLimits limits)
{
    internal static readonly IDisposable UnmanagedLease = new AdmissionLease(null, default, RealtimeNotificationAdmissionLimit.None);

    private static readonly AdmissionLease RejectedPrincipal = new(null, default, RealtimeNotificationAdmissionLimit.Principal);
    private static readonly AdmissionLease RejectedTenant = new(null, default, RealtimeNotificationAdmissionLimit.Tenant);
    private static readonly AdmissionLease RejectedNode = new(null, default, RealtimeNotificationAdmissionLimit.Node);

    private const string UntenantedPartition = "untenanted";
    private const string UnidentifiedPrincipal = "unidentified";
    private const string AnonymousPrefix = "anon:";

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Tenant, string Principal), int> _principalCounts = [];
    private readonly Dictionary<string, int> _tenantCounts = new(StringComparer.Ordinal);
    private int _activeSessions;

    public int ActiveSessions => Volatile.Read(ref _activeSessions);

    public AdmissionLease TryAcquire(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var partition = ResolvePartition(context);
        return TryReserve(partition) switch
        {
            RealtimeNotificationAdmissionLimit.None => new AdmissionLease(this, partition, RealtimeNotificationAdmissionLimit.None),
            RealtimeNotificationAdmissionLimit.Principal => RejectedPrincipal,
            RealtimeNotificationAdmissionLimit.Tenant => RejectedTenant,
            _ => RejectedNode,
        };
    }

    internal static IDisposable? TryOpen(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var limiter = context.RequestServices?.GetService<RealtimeNotificationSessionLimiter>();
        if (limiter is null)
        {
            return UnmanagedLease;
        }

        var partition = ResolvePartition(context);
        var rejectedBy = limiter.TryReserve(partition);
        if (rejectedBy == RealtimeNotificationAdmissionLimit.None)
        {
            return new AdmissionLease(limiter, partition, RealtimeNotificationAdmissionLimit.None);
        }

        WriteRejected(context.Response, rejectedBy);
        return null;
    }

    internal static void WriteRejected(HttpResponse response, RealtimeNotificationAdmissionLimit rejectedBy)
    {
        response.Headers.RetryAfter = RealtimeStreamAdmission.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        response.Headers.CacheControl = "no-store";
        response.StatusCode = rejectedBy == RealtimeNotificationAdmissionLimit.Node
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status429TooManyRequests;
    }

    internal readonly record struct AdmissionPartition(string? TenantKey, (string Tenant, string Principal) PrincipalKey);

    private static AdmissionPartition ResolvePartition(HttpContext context)
    {
        var tenancyEnabled = context.RequestServices?.GetService<IOptions<TenantContextOptions>>()?.Value.Enabled == true;
        var tenantId = tenancyEnabled ? TenantScopeHelpers.ResolveRequestTenantId(context) : null;
        var tenantKey = string.IsNullOrWhiteSpace(tenantId) ? null : "tenant:" + tenantId;
        var principalId = CanonicalSecurityActor.Resolve(context.User)?.ActorId ?? ResolveAnonymousPrincipalKey(context);
        return new AdmissionPartition(tenantKey, (tenantKey ?? UntenantedPartition, principalId));
    }

    private static string ResolveAnonymousPrincipalKey(HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is null)
        {
            return UnidentifiedPrincipal;
        }

        var normalized = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        return AnonymousPrefix + normalized;
    }

    private RealtimeNotificationAdmissionLimit TryReserve(AdmissionPartition partition)
    {
        lock (_gate)
        {
            if (_principalCounts.GetValueOrDefault(partition.PrincipalKey) >= limits.MaxPerPrincipal)
            {
                return RealtimeNotificationAdmissionLimit.Principal;
            }

            if (partition.TenantKey is { } tenantKey
                && _tenantCounts.GetValueOrDefault(tenantKey) >= limits.MaxPerTenant)
            {
                return RealtimeNotificationAdmissionLimit.Tenant;
            }

            if (_activeSessions >= limits.MaxPerNode)
            {
                return RealtimeNotificationAdmissionLimit.Node;
            }

            _principalCounts[partition.PrincipalKey] = _principalCounts.GetValueOrDefault(partition.PrincipalKey) + 1;
            if (partition.TenantKey is { } activeTenant)
            {
                _tenantCounts[activeTenant] = _tenantCounts.GetValueOrDefault(activeTenant) + 1;
            }

            Volatile.Write(ref _activeSessions, _activeSessions + 1);
            return RealtimeNotificationAdmissionLimit.None;
        }
    }

    private void Release(AdmissionPartition partition)
    {
        lock (_gate)
        {
            Decrement(_principalCounts, partition.PrincipalKey);
            if (partition.TenantKey is { } tenantKey)
            {
                Decrement(_tenantCounts, tenantKey);
            }

            Volatile.Write(ref _activeSessions, Math.Max(0, _activeSessions - 1));
        }
    }

    private static void Decrement<TKey>(Dictionary<TKey, int> counts, TKey key) where TKey : notnull
    {
        if (!counts.TryGetValue(key, out var current))
        {
            return;
        }

        if (current <= 1)
        {
            counts.Remove(key);
        }
        else
        {
            counts[key] = current - 1;
        }
    }

    internal sealed class AdmissionLease(
        RealtimeNotificationSessionLimiter? owner,
        AdmissionPartition partition,
        RealtimeNotificationAdmissionLimit rejectedBy) : IDisposable
    {
        private int _released;

        public bool Admitted => RejectedBy == RealtimeNotificationAdmissionLimit.None;

        public RealtimeNotificationAdmissionLimit RejectedBy { get; } = rejectedBy;

        public void Dispose()
        {
            if (owner is not null && Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(partition);
            }
        }
    }
}
