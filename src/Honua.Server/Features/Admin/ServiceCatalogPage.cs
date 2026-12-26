// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static class ServiceCatalogPage
{
    internal static bool FolderIsMissing(MetadataV2GraphSnapshot snapshot, string folderId, string? tenantId)
    {
        if (folderId.Length == 0 || folderId == "root")
        {
            return false;
        }

        return !snapshot.Graph.Folders.Any(folder =>
            !folder.Deleted
            && folder.Metadata.Id == folderId
            && MetadataV2TenantVisibility.IsVisibleToTenant(folder.Metadata.Tenant, tenantId));
    }

    internal static ServiceListPage Create(MetadataV2GraphSnapshot snapshot, AdminListQuery query, string? tenantId = null)
        => Create(snapshot, query, new ServiceListScope { TenantId = tenantId });

    internal static ServiceListPage Create(MetadataV2GraphSnapshot snapshot, AdminListQuery query, ServiceListScope scope)
    {
        var matches = MatchingServices(snapshot, query, scope.TenantId)
            .GroupBy(service => service.Metadata.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => ToSummary(snapshot, group, scope))
            .ToList();
        matches.Sort(static (left, right) => string.Compare(
            left.ServiceName, right.ServiceName, StringComparison.OrdinalIgnoreCase));

        return new ServiceListPage
        {
            Items = TakePage(matches, query),
            Page = query.Page,
            PageSize = query.PageSize,
            Total = matches.Count,
            LayerTotal = matches.Sum(match => match.LayerCount),
        };
    }

    private static IEnumerable<MetadataV2Service> MatchingServices(
        MetadataV2GraphSnapshot snapshot,
        AdminListQuery query,
        string? tenantId)
    {
        var services = snapshot.Graph.Services.Where(service =>
            MetadataV2TenantVisibility.IsVisibleToTenant(service.Metadata.Tenant, tenantId));
        if (query.FolderId.Length > 0)
        {
            services = query.FolderId == "root"
                ? services.Where(service => service.FolderId is null)
                : services.Where(service => service.FolderId == query.FolderId);
        }

        if (query.ConnectionId is { } connectionId && query.StorageLayerId is { } storageLayerId)
        {
            // Filter logical service names so protocol entries retain their union in the summary.
            var scope = new LayerScope(connectionId, storageLayerId)
            {
                TenantId = tenantId,
                ManagedConnectionId = query.ManagedConnectionId,
            };
            var names = services.Where(service => snapshot.Index.PublicationsByService[service.Metadata.Id]
                .Any(publication => MatchesLayer(snapshot, publication, scope)))
                .Select(service => service.Metadata.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            services = services.Where(service => names.Contains(service.Metadata.Name));
        }

        if (string.IsNullOrEmpty(query.NameQuery))
        {
            return services;
        }

        return services.Where(service =>
            service.Metadata.Name.Contains(query.NameQuery, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record LayerScope(Guid ConnectionId, int StorageLayerId)
    {
        public string? TenantId { get; init; }

        public Guid? ManagedConnectionId { get; init; }
    }

    private static bool MatchesLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        LayerScope scope)
    {
        var resource = snapshot.ResolveResource(publication);
        var binding = snapshot.ResolveStorageBinding(publication);
        return resource is not null && binding is not null
            && binding.ResourceId == resource.Metadata.Id
            && binding.StorageLayerId == scope.StorageLayerId
            && (binding.ConnectionId is null
                ? scope.ManagedConnectionId == scope.ConnectionId
                : Guid.TryParse(binding.ConnectionId, out var boundConnection) && boundConnection == scope.ConnectionId)
            && MetadataV2TenantVisibility.IsVisibleToTenant(publication.Metadata.Tenant, scope.TenantId)
            && MetadataV2TenantVisibility.IsVisibleToTenant(resource.Metadata.Tenant, scope.TenantId)
            && MetadataV2TenantVisibility.IsVisibleToTenant(binding.Metadata.Tenant, scope.TenantId);
    }

    // Protocol entries for one logical service share Metadata.Name.
    private static ServiceSummary ToSummary(
        MetadataV2GraphSnapshot snapshot,
        IGrouping<string, MetadataV2Service> sameName,
        ServiceListScope scope)
    {
        var representative = sameName.First();
        var enabled = sameName
            .SelectMany(service => service.Protocols)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var layerCount = sameName
            .SelectMany(service => snapshot.Index.PublicationsByService[service.Metadata.Id])
            .Where(publication => IsListedLayer(snapshot, publication))
            .Select(publication => publication.ResourceId)
            .Distinct(StringComparer.Ordinal)
            .Count();
        return new ServiceSummary
        {
            ServiceName = representative.Metadata.Name,
            ConnectionId = ResolveConnectionId(snapshot, sameName, scope.ManagedConnectionId),
            FolderMutationIssues = MetadataV2FolderPreflight.Inspect(snapshot.Graph, representative),
            FolderId = representative.FolderId,
            FolderName = MetadataV2ServicePaths.FolderName(snapshot.Graph, representative),
            PublicName = representative.EffectivePublicName,
            Title = representative.Metadata.Title,
            Description = representative.Metadata.Description ?? string.Empty,
            LayerCount = layerCount,
            EnabledProtocols = enabled.Length == 0 ? scope.UnlistedProtocols : enabled,
        };
    }

    private static bool IsListedLayer(MetadataV2GraphSnapshot snapshot, MetadataV2Layer publication)
    {
        if (ServiceProtocols.IsPreferredPublicationType(ServiceProtocols.ImageServer, publication.PublicationType))
        {
            return false;
        }

        var resource = snapshot.ResolveResource(publication);
        return resource?.Type != MetadataV2ObjectType.RasterDataset;
    }

    private static string? ResolveConnectionId(
        MetadataV2GraphSnapshot snapshot,
        IGrouping<string, MetadataV2Service> sameName,
        Guid? managedConnectionId)
    {
        var explicitId = sameName
            .Select(static service => service.ConnectionId)
            .FirstOrDefault(static id => !string.IsNullOrWhiteSpace(id));
        if (explicitId is not null)
        {
            return explicitId;
        }

        var managedId = managedConnectionId?.ToString("D");
        var bindingConnectionIds = sameName
            .SelectMany(service => snapshot.Index.PublicationsByService[service.Metadata.Id])
            .Select(publication => snapshot.ResolveStorageBinding(publication))
            .Where(static binding => binding is not null)
            .Select(binding => !string.IsNullOrWhiteSpace(binding!.ConnectionId) ? binding.ConnectionId : managedId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (bindingConnectionIds.Length == 1)
        {
            return bindingConnectionIds[0];
        }

        if (bindingConnectionIds.Length > 1)
        {
            return managedId is not null && bindingConnectionIds.Contains(managedId, StringComparer.OrdinalIgnoreCase)
                ? managedId
                : bindingConnectionIds[0];
        }

        return managedId;
    }

    private static ServiceSummary[] TakePage(List<ServiceSummary> matches, AdminListQuery query)
    {
        var start = (query.Page - 1) * query.PageSize;
        if (start >= matches.Count)
        {
            return [];
        }

        return matches.Skip(start).Take(query.PageSize).ToArray();
    }
}

// A service that lists no protocols serves every protocol the install can serve.
internal sealed record ServiceListScope
{
    public string? TenantId { get; init; }

    public string[] UnlistedProtocols { get; init; } = ServiceProtocols.All;

    public Guid? ManagedConnectionId { get; init; }
}
