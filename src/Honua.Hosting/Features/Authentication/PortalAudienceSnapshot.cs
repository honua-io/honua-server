// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;

namespace Honua.Infrastructure.Authentication;

internal interface IPortalAudienceSnapshotProvider
{
    Task<IReadOnlySet<string>> GetServiceIdsAsync(
        string username, string? tenantId, CancellationToken cancellationToken);

    Task<IReadOnlySet<string>> GetServiceIdsAsync(
        string username, TenantReadScope scope, CancellationToken cancellationToken);
}

// A stream's background refresh replaces the grant while the request thread reads it, so the
// request items hold one holder whose value is swapped atomically.
internal static class PortalAudienceSnapshot
{
    internal static readonly object Key = new();

    private sealed class Holder
    {
        private readonly object _gate = new();
        private IReadOnlySet<string>? _serviceIds;
        private long _version;

        internal IReadOnlySet<string>? ServiceIds
        {
            get
            {
                lock (_gate)
                {
                    return _serviceIds;
                }
            }
        }

        internal long Clear()
        {
            lock (_gate)
            {
                _serviceIds = null;
                return ++_version;
            }
        }

        internal void Set(IReadOnlySet<string> serviceIds)
        {
            lock (_gate)
            {
                _version++;
                _serviceIds = serviceIds;
            }
        }

        internal void SetIfCurrent(long version, IReadOnlySet<string> serviceIds)
        {
            lock (_gate)
            {
                if (_version == version)
                {
                    _serviceIds = serviceIds;
                }
            }
        }
    }

    // Called on the request thread before any background refresh can run.
    internal static void Attach(HttpContext context)
    {
        if (context.Items[Key] is not Holder)
        {
            var holder = new Holder();
            if (context.Items[Key] is IReadOnlySet<string> existing)
            {
                holder.Set(existing);
            }

            context.Items[Key] = holder;
        }
    }

    internal static void Set(HttpContext context, IReadOnlySet<string> serviceIds)
    {
        if (context.Items[Key] is Holder holder)
        {
            holder.Set(serviceIds);
        }
        else
        {
            var created = new Holder();
            created.Set(serviceIds);
            context.Items[Key] = created;
        }
    }

    internal static async Task RefreshAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var provider = context.RequestServices.GetService<IPortalAudienceSnapshotProvider>();
        if (provider is null)
        {
            return;
        }

        // Clear the previous grant before querying so a failed refresh cannot retain it,
        // and guard the write with the holder version so a late older read cannot restore it.
        var version = Clear(context);
        if (context.User.Identity?.IsAuthenticated == true
            && context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } username
            && PortalResourceReadAuthorizer.TryGetTrustedTenant(context, out _))
        {
            var scope = TenantReadScope.For(context.RequestServices.GetService<ITenantContext>());
            var serviceIds = await provider.GetServiceIdsAsync(username, scope, cancellationToken).ConfigureAwait(false);
            if (version is { } expected && context.Items[Key] is Holder holder)
            {
                holder.SetIfCurrent(expected, serviceIds);
            }
            else
            {
                Set(context, serviceIds);
            }
        }
    }

    internal static bool HasService(HttpContext context, string serviceId)
        => context.Items.TryGetValue(Key, out var value)
            && value is Holder { ServiceIds: { } serviceIds }
            && serviceIds.Contains(serviceId);

    private static long? Clear(HttpContext context)
        => context.Items[Key] is Holder holder ? holder.Clear() : null;
}
