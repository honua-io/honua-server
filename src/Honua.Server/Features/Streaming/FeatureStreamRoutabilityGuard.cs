// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Streaming;

internal sealed class FeatureStreamRoutabilityGuard
{
    private long _nextRefreshGeneration;
    private RoutabilityState _state = RoutabilityState.Empty;

    public long BeginRefresh() => Interlocked.Increment(ref _nextRefreshGeneration);

    public bool HasValidState => ValidRoutes is not null;

    // Identifies the routes in use, so that a caller can tell whether they changed during a check.
    public object? ValidRoutes => Volatile.Read(ref _state) is { IsValid: true } state ? state : null;

    public ValueTask<MetadataV2GraphSnapshot> RefreshAsync(
        IMetadataV2GraphProvider provider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return RefreshAsync(provider.GetCurrentAsync, cancellationToken);
    }

    public async ValueTask<MetadataV2GraphSnapshot> RefreshAsync(
        Func<CancellationToken, ValueTask<MetadataV2GraphSnapshot>> readSnapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readSnapshot);

        var refreshGeneration = BeginRefresh();
        try
        {
            var snapshot = await readSnapshot(cancellationToken).ConfigureAwait(false);
            Update(refreshGeneration, snapshot);
            return snapshot;
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            // A caller that stops waiting says nothing about the routes that other sessions use.
            Invalidate(refreshGeneration);
            throw;
        }
    }

    public void Update(long refreshGeneration, MetadataV2GraphSnapshot snapshot)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(refreshGeneration);
        ArgumentNullException.ThrowIfNull(snapshot);

        var exactServiceIds = new HashSet<string>(
            snapshot.Graph.Services.Select(static service => service.Metadata.Id),
            StringComparer.Ordinal);
        var exactRoutes = new HashSet<string>(StringComparer.Ordinal);
        var nameRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nameRouteServiceIds = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var routedLayers = new Dictionary<int, string>();
        var layerServiceIds = FeatureStreamEndpoints.ResolveStreamLayerServiceIds(snapshot);
        foreach (var service in snapshot.Graph.Services)
        {
            foreach (var publication in snapshot.Index.PublicationsByService[service.Metadata.Id])
            {
                if (!snapshot.IsRoutable(publication))
                {
                    continue;
                }

                var resource = snapshot.ResolveResource(publication);
                var layerId = snapshot.ResolveStorageLayerId(publication)
                    ?? (resource is null ? null : snapshot.ResolveStorageLayerId(resource))
                    ?? publication.LayerIndex;
                if (!layerId.HasValue)
                {
                    continue;
                }

                exactRoutes.Add(RouteKey(service.Metadata.Id, layerId.Value));
                routedLayers[layerId.Value] = layerServiceIds.GetValueOrDefault(layerId.Value, string.Empty);
                var nameRoute = RouteKey(service.Metadata.Name, layerId.Value);
                nameRoutes.Add(nameRoute);
                if (!nameRouteServiceIds.TryGetValue(nameRoute, out var serviceIds))
                {
                    serviceIds = new HashSet<string>(StringComparer.Ordinal);
                    nameRouteServiceIds.Add(nameRoute, serviceIds);
                }

                serviceIds.Add(service.Metadata.Id);
            }
        }

        var next = new RoutabilityState(
            refreshGeneration,
            exactServiceIds,
            exactRoutes,
            nameRoutes,
            nameRouteServiceIds,
            routedLayers,
            IsValid: true);
        while (true)
        {
            var current = Volatile.Read(ref _state);
            if (next.RefreshGeneration < current.RefreshGeneration)
            {
                return;
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current))
            {
                return;
            }
        }
    }

    public void Invalidate(long refreshGeneration)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(refreshGeneration);

        while (true)
        {
            var current = Volatile.Read(ref _state);
            if (refreshGeneration < current.RefreshGeneration)
            {
                return;
            }

            var invalid = new RoutabilityState(
                refreshGeneration,
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase),
                [],
                IsValid: false);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, invalid, current), current))
            {
                return;
            }
        }
    }

    // True when some service publishes the layer: a change made in the database names no service.
    public bool IsLayerRoutable(int layerId) => Volatile.Read(ref _state).RoutedLayers.ContainsKey(layerId);

    public string? ResolveLayerServiceId(int layerId)
        => Volatile.Read(ref _state).RoutedLayers.GetValueOrDefault(layerId);

    public bool IsRoutable(string serviceId, int layerId)
        => IsRoutable(serviceId, layerId, resolvedServiceId: null);

    public bool IsRoutable(string serviceId, int layerId, string? resolvedServiceId)
    {
        var state = Volatile.Read(ref _state);
        var routeKey = RouteKey(serviceId, layerId);
        if (state.ExactServiceIds.Contains(serviceId))
        {
            return (resolvedServiceId is null ||
                    string.Equals(serviceId, resolvedServiceId, StringComparison.Ordinal)) &&
                   state.ExactRoutes.Contains(routeKey);
        }

        if (resolvedServiceId is null)
        {
            return state.NameRoutes.Contains(routeKey);
        }

        return state.NameRouteServiceIds.TryGetValue(routeKey, out var serviceIds) &&
               serviceIds.Contains(resolvedServiceId);
    }

    private static string RouteKey(string serviceId, int layerId)
        => string.Concat(serviceId, "\u001f", layerId.ToString(CultureInfo.InvariantCulture));

    private sealed record RoutabilityState(
        long RefreshGeneration,
        HashSet<string> ExactServiceIds,
        HashSet<string> ExactRoutes,
        HashSet<string> NameRoutes,
        Dictionary<string, HashSet<string>> NameRouteServiceIds,
        Dictionary<int, string> RoutedLayers,
        bool IsValid)
    {
        public static RoutabilityState Empty { get; } = new(
            0,
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase),
            [],
            IsValid: false);
    }
}
