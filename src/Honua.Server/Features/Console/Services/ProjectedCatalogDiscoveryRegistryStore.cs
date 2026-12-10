// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Helpers;
#if !HONUA_EXCLUDE_GEOSERVICES
using Honua.Protocols.GeoServices.Catalog;
#endif
using Honua.Server.Features.Console.Models;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Console.Services;

internal sealed class ProjectedCatalogDiscoveryRegistryStore(
    IOptions<CatalogDiscoveryOptions> options,
    IMetadataV2GraphProvider graphProvider,
    ITenantContext tenantContext,
    IHttpContextAccessor httpContextAccessor) : ICatalogDiscoveryRegistryStore
{
    public async Task<CatalogDiscoveryRegistry?> GetRegistryAsync(string environmentId, CancellationToken cancellationToken = default)
    {
        var projection = await ReadAsync(environmentId, cancellationToken).ConfigureAwait(false);
        return projection is null ? null : new CatalogDiscoveryRegistry
        {
            EnvironmentId = projection.Environment.Id,
            EnvironmentName = projection.Environment.DisplayName ?? projection.Environment.Id,
            PublicHost = projection.BaseUrl,
            Endpoints = projection.Entries.Count == 0 ? [] : [Endpoint(projection)],
            AutoDefaultCount = projection.Entries.Count == 0 ? 0 : 1,
        };
    }

    public async Task<CatalogEndpointDetail?> GetEndpointAsync(string environmentId, string endpointKey, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(endpointKey, CatalogDialects.GeoServices, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var projection = await ReadAsync(environmentId, cancellationToken).ConfigureAwait(false);
        return projection is null || projection.Entries.Count == 0 ? null : new CatalogEndpointDetail
        {
            Endpoint = Endpoint(projection),
            AutoMirror = true,
            Items = projection.Entries.Select(entry => new CatalogEndpointItem
            {
                Id = ItemId(projection.Environment, entry),
                Title = entry.DisplayName,
                FromService = entry.DisplayName,
                Resource = entry.Url,
            }).ToArray(),
        };
    }

    public async Task<CatalogItem?> GetItemAsync(string environmentId, string endpointKey, string itemId, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(endpointKey, CatalogDialects.GeoServices, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var projection = await ReadAsync(environmentId, cancellationToken).ConfigureAwait(false);
        if (projection is null)
        {
            return null;
        }

        var entry = projection.Entries.FirstOrDefault(entry => string.Equals(ItemId(projection.Environment, entry), itemId, StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : new CatalogItem
        {
            Id = ItemId(projection.Environment, entry),
            Title = entry.DisplayName,
            AutoMirror = true,
            Live = true,
            BackingServiceCount = 1,
            Groups =
            [
                new CatalogItemFieldGroup
                {
                    Title = "Identity",
                    Scope = "resource-derived",
                    Fields =
                    [
                        new CatalogItemField { Label = "Service", State = CatalogFieldStates.System, Value = entry.DisplayName },
                        new CatalogItemField { Label = "Protocol", State = CatalogFieldStates.Calculated, Value = entry.Type, DerivedFrom = entry.Url },
                        new CatalogItemField { Label = "URL", State = CatalogFieldStates.Calculated, Value = entry.Url, DerivedFrom = entry.DisplayName },
                    ],
                },
            ],
        };
    }

    private async Task<EnvironmentProjection?> ReadAsync(string environmentId, CancellationToken cancellationToken)
    {
        var environment = options.Value.Environments.FirstOrDefault(value => string.Equals(value.Id, environmentId, StringComparison.OrdinalIgnoreCase));
        var context = httpContextAccessor.HttpContext;
        if (environment is null || context is null ||
            !tenantContext.RequireTenantId(out var tenantId, out _) ||
            !string.Equals(tenantId, environment.TenantId, StringComparison.Ordinal))
        {
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var scoped = FilterSnapshot(snapshot, environment);
        var entries = await ReadCatalogEntriesAsync(context, scoped).ConfigureAwait(false);
        return new EnvironmentProjection(environment, BaseUrlResolver.GetBaseUrl(context), entries);
    }

    internal static MetadataV2GraphSnapshot FilterSnapshot(MetadataV2GraphSnapshot snapshot, CatalogDiscoveryEnvironmentOptions environment)
    {
        bool Visible(MetadataV2ObjectMetadata metadata) =>
            string.Equals(metadata.Namespace, environment.Namespace, StringComparison.Ordinal) &&
            MetadataV2TenantVisibility.IsVisibleToTenant(metadata.Tenant, environment.TenantId);

        var services = snapshot.Graph.Services.Where(service => Visible(service.Metadata)).ToArray();
        var resources = snapshot.Graph.Resources.Where(resource => Visible(resource.Metadata)).ToArray();
        var serviceIds = services.Select(static service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        var resourceIds = resources.Select(static resource => resource.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        var publications = snapshot.Graph.Publications.Where(publication =>
            Visible(publication.Metadata) && serviceIds.Contains(publication.ServiceId) && resourceIds.Contains(publication.ResourceId)).ToArray();
        return new MetadataV2GraphSnapshot(snapshot.Graph with
        {
            Services = services,
            Resources = resources,
            Publications = publications,
        }, snapshot.Etag, snapshot.LoadedAt);
    }

    private static CatalogEndpoint Endpoint(EnvironmentProjection projection) => new()
    {
        Key = CatalogDialects.GeoServices,
        Title = "GeoServices catalog",
        Dialect = CatalogDialects.GeoServices,
        Enabled = true,
        AutoDefault = true,
        Url = projection.BaseUrl + "/rest/services",
        Entries = projection.Entries.Count,
        Feeders = projection.Entries.Select(static entry => new CatalogFeeder
        {
            Kind = entry.Type == "FeatureServer" ? "feature-server" : "map-server",
            Label = entry.DisplayName,
        }).ToArray(),
    };

    private static async Task<IReadOnlyList<CatalogEntry>> ReadCatalogEntriesAsync(
        HttpContext context, MetadataV2GraphSnapshot snapshot)
    {
#if HONUA_EXCLUDE_GEOSERVICES
        _ = context;
        _ = snapshot;
        await Task.CompletedTask.ConfigureAwait(false);
        return [];
#else
        var projected = await GeoServicesCatalogProjection.ReadFeatureMapAsync(context, snapshot).ConfigureAwait(false);
        return projected.Select(static entry => new CatalogEntry(entry.Name, entry.Type, entry.Url, entry.DisplayName ?? entry.Name)).ToArray();
#endif
    }

    private static string ItemId(CatalogDiscoveryEnvironmentOptions environment, CatalogEntry entry) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            environment.Id.ToUpperInvariant() + "\0" + environment.TenantId + "\0" + environment.Namespace + "\0" + entry.Name + "\0" + entry.Type))).ToLowerInvariant();

    private sealed record CatalogEntry(string Name, string Type, string Url, string DisplayName);

    private sealed record EnvironmentProjection(
        CatalogDiscoveryEnvironmentOptions Environment, string BaseUrl, IReadOnlyList<CatalogEntry> Entries);
}
